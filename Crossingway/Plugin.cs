using Crossingway.Common;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;

namespace Crossingway;

public class Plugin : IDalamudPlugin
{
	private const string _command = "/cw";
	// 同時存在的網頁彈出視窗上限；超過的 window.open 直接丟掉。
	private const int MaxPopups = 4;

	private readonly DependencyManager _dependencyManager;
	private readonly Dictionary<Guid, Overlay> _overlays = new();
	private readonly string _pluginConfigDir;
	private readonly string _pluginDir;

	private RenderProcess? _renderProcess;
	private ActHandler _actHandler;
	private Settings? _settings;
	private Services _services;
	private volatile bool _disposed;

	public Plugin(IDalamudPluginInterface pluginInterface)
	{
		// init services
		_services = pluginInterface.Create<Services>()!;

		_pluginDir = pluginInterface.AssemblyLocation.DirectoryName ?? "";
		if (String.IsNullOrEmpty(_pluginDir))
		{
			throw new Exception("Could not determine plugin directory");
		}

		Localization.Init(_pluginDir);

		_pluginConfigDir = pluginInterface.GetPluginConfigDirectory();

		_actHandler = new ActHandler();

		_dependencyManager = new DependencyManager(_pluginDir, _pluginConfigDir);
		_dependencyManager.DependenciesReady += (_, _) => DependenciesReady();
		_dependencyManager.Initialise();

		// Hook up render hook
		pluginInterface.UiBuilder.Draw += Render;
	}

	// Required for LivePluginLoader support
	public string AssemblyLocation { get; } = Assembly.GetExecutingAssembly().Location;
	public string Name => "Crossingway";

	public void Dispose()
	{
		_disposed = true;
		Services.PluginInterface.UiBuilder.Draw -= Render;

		foreach (Overlay overlay in _overlays.Values) { overlay.Dispose(); }

		_overlays.Clear();

		_renderProcess?.Dispose();

		_settings?.Dispose();

		Services.CommandManager.RemoveHandler(_command);

		ShutdownWndProcHook();
		DxHandler.Shutdown();

		_dependencyManager.Dispose();
	}

	private void DependenciesReady()
	{
		// 先讀設定：設定檔壞（反序列化擲例外）時還沒啟動任何行程或掛勾，載入失敗不留殘骸。
		// 物件先建好、渲染行程啟動之後才指派給 _settings（原本的順序理由：避免疊加層拿到 null 的渲染行程）。
		Settings settings = new();
		try
		{
			StartRendering(settings);
		}
		catch
		{
			// 之後的步驟擲例外：收掉已啟動的渲染行程與訂閱再往外擲（建構子路徑＝載入失敗、不會有 Dispose）。
			WndProcHandler.WndProcMessage -= OnWndProc;
			_settings = null;
			_renderProcess?.Dispose();
			_renderProcess = null;
			Services.CommandManager.RemoveHandler(_command);
			DxHandler.Shutdown();
			throw;
		}
	}

	private void StartRendering(Settings settings)
	{
		// Spin up DX handling from the plugin interface
		DxHandler.Initialise(Services.PluginInterface);

		// Spin up WndProc hook
		WndProcHandler.WndProcMessage += OnWndProc;

		// Boot the render process. This has to be done before initialising settings to prevent a
		// race condition overlays receiving a null reference.
		int pid = Process.GetCurrentProcess().Id;
		_renderProcess = new RenderProcess(pid, _pluginDir, _pluginConfigDir, _dependencyManager, Services.PluginLog);
		_renderProcess.Rpc!.RendererReady += msg =>
		{
			if (!msg.HasDxSharedTexturesSupport)
			{
				Services.PluginLog.Information("D3D11 shared textures not supported; using shared memory IPC.");
			}

			// RPC callbacks arrive on the render process IPC thread; while unloading the
			// dispatch below would run inline there instead of on the framework thread.
			if (FrameworkUnloadGuard.ShouldSkip("hydrate overlays"))
				return;

			Services.Framework.RunOnFrameworkThread(() =>
			{
				if (_disposed)
					return;

				// 新行程不認得既有疊加層：還在等材質的那些重送 NewOverlay（崩潰當下送出的那一發可能被丟掉）。
				foreach (Overlay overlay in _overlays.Values) { overlay.RequestResendIfPending(); }

				if (_settings is not null)
				{
					_settings.HydrateOverlays();
				}
			});
		};
		_renderProcess.Rpc.SetCursor += msg =>
		{
			if (FrameworkUnloadGuard.ShouldSkip("set cursor"))
				return;

			Services.Framework.RunOnFrameworkThread(() =>
			{
				if (_disposed)
					return;

				Guid guid = new(msg.Guid.Span);
				Overlay? overlay = _overlays.Values.FirstOrDefault(overlay => overlay.RenderGuid == guid);
				overlay?.SetCursor(msg.Cursor);
			});
		};
		_renderProcess.Rpc.UpdateTexture += msg =>
		{
			if (FrameworkUnloadGuard.ShouldSkip("update texture"))
				return;

			Services.Framework.RunOnFrameworkThread(() =>
			{
				if (_disposed)
					return;

				Guid guid = new(msg.Guid.Span);
				if (_overlays.TryGetValue(guid, out Overlay? overlay))
				{
					if (msg.SharedMemoryName is string sharedMemName)
					{
						overlay.SetSharedMemoryTexture(sharedMemName, msg.Width, msg.Height);
					}
					else
					{
						overlay.SetTexture((IntPtr)msg.TextureHandle);
					}
				}
				else
				{
					Services.PluginLog.Error("Overlay Id not found");
				}
			});
		};
		_renderProcess.Rpc.OpenPopup += msg =>
		{
			if (FrameworkUnloadGuard.ShouldSkip("open popup"))
				return;

			Services.Framework.RunOnFrameworkThread(() =>
			{
				if (_disposed)
					return;

				// 只開 http／https，同時存在的彈出視窗有上限（渲染端另外只放行使用者點擊開的）。
				if (!Uri.TryCreate(msg.Url, UriKind.Absolute, out Uri? popupUri)
				    || (popupUri.Scheme != Uri.UriSchemeHttp && popupUri.Scheme != Uri.UriSchemeHttps))
				{
					Services.PluginLog.Information("Popup ignored: only http/https addresses can open a window.");
					return;
				}

				if (_overlays.Values.Count(o => o.IsPopup) >= MaxPopups)
				{
					Services.PluginLog.Information($"Popup ignored: {MaxPopups} popup windows are already open.");
					return;
				}

				Guid parentGuid = new(msg.ParentGuid.Span);
				// Find parent overlay to inherit cache name (so localStorage/cookies are shared)
				Overlay? parent = _overlays.Values.FirstOrDefault(o => o.RenderGuid == parentGuid);
				string cacheName = parent?.ConfigName ?? "popup";

				var popupConfig = new InlayConfiguration
				{
					Guid = Guid.NewGuid(),
					Name = cacheName,
					Url = msg.Url,
					Framerate = 60,
					Zoom = 100f,
					Opacity = 100f,
					CustomCss = ""
				};

				var popupOverlay = new Overlay(_renderProcess, popupConfig, _pluginDir,
					isPopup: true, popupWidth: msg.Width, popupHeight: msg.Height);

				popupOverlay.PopupClosed += (_, _) =>
				{
					if (FrameworkUnloadGuard.ShouldSkip("close popup"))
						return;

					Services.Framework.RunOnFrameworkThread(() =>
					{
						if (_disposed)
							return;
						if (_overlays.Remove(popupConfig.Guid, out var removed))
							removed.Dispose();
					});
				};

				_overlays.TryAdd(popupConfig.Guid, popupOverlay);
			});
		};
		_renderProcess.Start();

		// Prep settings
		_settings = settings;
		if (_settings is not null)
		{
			_settings.OverlayAdded += OnOverlayAdded;
			_settings.OverlayNavigated += OnOverlayNavigated;
			_settings.OverlayDebugged += OnOverlayDebugged;
			_settings.OverlayRemoved += OnOverlayRemoved;
			_settings.OverlayZoomed += OnOverlayZoomed;
			_settings.OverlayMuted += OnOverlayMuted;
			_actHandler.AvailabilityChanged += OnActAvailabilityChanged;
			_settings.OverlayUserCssChanged += OnUserCssChanged;
		}

		// Hook up the main BW command
		Services.CommandManager.AddHandler(_command,
			new CommandInfo(HandleCommand) {HelpMessage = "Control Crossingway from the chat line! Type '/cw config' or open the settings for more info.".Loc(), ShowInHelp = true});

		// Last, so a throw above (which can fail the plugin load without Dispose) never leaves a subclass behind.
		InstallWndProcHook(DxHandler.WindowHandle);
	}

	private void InstallWndProcHook(IntPtr hWnd)
	{
		// Subclassing only works from the window's thread; the constructor runs on a pool thread.
		if (FrameworkUnloadGuard.ShouldSkip("install window message hook"))
			return;

		Services.Framework.RunOnFrameworkThread(() =>
		{
			if (_disposed)
				return;

			WndProcHandler.Result result;
			try { result = WndProcHandler.Install(hWnd); }
			catch (Exception e)
			{
				Services.PluginLog.Information($"Window message hook not installed: {e.GetType().Name}: {e.Message}");
				return;
			}

			Services.PluginLog.Information($"Window message hook install: {result} (thread {Environment.CurrentManagedThreadId}).");

			if (_disposed)
				ShutdownWndProcHook();
		});
	}

	private static void ShutdownWndProcHook()
	{
		WndProcHandler.Result result = WndProcHandler.Shutdown();
		if (result is not (WndProcHandler.Result.Ok or WndProcHandler.Result.NotInstalled))
			Services.PluginLog.Information($"Window message hook removal: {result}; callback kept alive until the game exits.");
	}

	private (bool, long) OnWndProc(WindowsMessage msg, ulong wParam, long lParam)
	{
		// Notify all the overlays of the wndproc, respond with the first capturing response (if any)
		// TODO: Yeah this ain't great but realistically only one will capture at any one time for now.
		// Plain foreach over the struct enumerator: same order, same short-circuit and same
		// version check as the former Select/FirstOrDefault, without per-message allocations.
		foreach (KeyValuePair<Guid, Overlay> pair in _overlays)
		{
			(bool, long) response = pair.Value.WndProcMessage(msg, wParam, lParam);
			if (response.Item1) { return response; }
		}

		return default;
	}

	private void OnActAvailabilityChanged(object? sender, bool e)
	{
		_settings?.OnActAvailabilityChanged(e);
	}

	private void OnOverlayAdded(object? sender, InlayConfiguration overlayConfig)
	{
		if (_renderProcess is null || _settings is null)
		{
			return;
		}

		// 已經有了就不再建（重新就緒、ACT 勾選框都會對既有的疊加層再發一次）：先 new 再 TryAdd 會留下掛著事件的孤兒。
		if (_overlays.ContainsKey(overlayConfig.Guid))
			return;

		Overlay overlay = new(_renderProcess, overlayConfig, _pluginDir);
		_overlays.Add(overlayConfig.Guid, overlay);
	}

	private void OnOverlayNavigated(object? sender, InlayConfiguration config)
	{
		if (_overlays.TryGetValue(config.Guid, out var overlay))
			overlay.Navigate(config.Url);
	}

	private void OnOverlayDebugged(object? sender, InlayConfiguration config)
	{
		if (_overlays.TryGetValue(config.Guid, out var overlay))
			overlay.Debug();
	}

	private void OnOverlayRemoved(object? sender, InlayConfiguration config)
	{
		if (_overlays.Remove(config.Guid, out var overlay))
		{
			overlay.Dispose();
		}
	}

	private void OnOverlayZoomed(object? sender, InlayConfiguration config)
	{
		if (_overlays.TryGetValue(config.Guid, out var overlay))
			overlay.Zoom(config.Zoom);
	}

	private void OnOverlayMuted(object? sender, InlayConfiguration config)
	{
		if (_overlays.TryGetValue(config.Guid, out var overlay))
			overlay.Mute(config.Muted);
	}

	private void OnUserCssChanged(object? sender, InlayConfiguration config)
	{
		// 停用中（或 ACT 沒在跑）的疊加層不在清單裡：設定值已存，建立時會帶入。
		if (_overlays.TryGetValue(config.Guid, out var overlay))
			overlay.InjectUserCss(config.CustomCss);
	}

	private void Render()
	{
		if (_disposed)
			return;

		_dependencyManager.Render();
		_settings?.Render();

		ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));
		try
		{
			_renderProcess?.EnsureRenderProcessIsAlive();
			_actHandler.Check();

			foreach (Overlay overlay in _overlays.Values) { overlay.Render(); }
		}
		finally
		{
			ImGui.PopStyleVar();
		}
	}

	private void HandleCommand(string command, string rawArgs)
	{
		// Docs complain about perf of multiple splits.
		// I'm not convinced this is a sufficiently perf-critical path to care.
		string[] args = rawArgs.Split(null as char[], 2, StringSplitOptions.RemoveEmptyEntries);

		if (args.Length == 0)
		{
			Services.Chat.PrintError(
				"No subcommand specified. Valid subcommands are: config,overlay.".Loc());
			return;
		}

		string subcommandArgs = args.Length > 1 ? args[1] : "";

		switch (args[0])
		{
			case "config":
				_settings?.HandleConfigCommand(subcommandArgs);
				break;
			case "inlay":
				_settings?.HandleOverlayCommand(subcommandArgs);
				break;
			case "overlay":
				_settings?.HandleOverlayCommand(subcommandArgs);
				break;
			default:
				Services.Chat.PrintError(
					"Unknown subcommand '??'. Valid subcommands are: config,overlay,inlay.".Loc(args[0]));
				break;
		}
	}
}