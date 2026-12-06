using Dalamud.Interface;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Crossingway;

// ReSharper disable once ClassNeverInstantiated.Global
internal class Settings : IDisposable
{
	public event EventHandler<InlayConfiguration>? OverlayAdded;
	public event EventHandler<InlayConfiguration>? OverlayNavigated;
	public event EventHandler<InlayConfiguration>? OverlayDebugged;
	public event EventHandler<InlayConfiguration>? OverlayRemoved;
	public event EventHandler<InlayConfiguration>? OverlayZoomed;
	public event EventHandler<InlayConfiguration>? OverlayMuted;
	public event EventHandler<InlayConfiguration>? OverlayUserCssChanged;
	public readonly Configuration Config;
	private bool _actAvailable = false;

#if DEBUG
	private bool _open = true;
#else
	private bool _open;
#endif

	private InlayConfiguration? _selectedOverlay;

	// Memory only. Auto-select runs on the opening frame alone, so a manual "General" click
	// sticks for this open, and deleting one of two overlays never jumps onto the survivor.
	private bool _wasOpen;
	private const long DeleteHintMs = 2000;
	private long _deleteHintUntil; // Environment.TickCount64 deadline; 0 = no hint.

	// Saving happens only on the framework thread (Render, chat commands, Dispose), the same thread
	// that mutates Config.Inlays, so serialization never races a list edit. No thread-pool timer:
	// an exception escaping one would end the game process.
	private const long SaveDebounceMs = 1000;
	private const long SaveRetryMs = 5000;
	private long _saveDueAt; // Environment.TickCount64 deadline; 0 = nothing pending.
	private bool _disposed;
	private int _saveFailureLogged;

	public Settings()
	{
		Services.PluginInterface.UiBuilder.OpenConfigUi += () => _open = true;
		Config = Services.PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
	}

	public void Dispose()
	{
		if (_disposed) { return; }

		// An edit still inside its debounce window is written now instead of being lost; nothing saves after this.
		if (_saveDueAt != 0) { SaveSettings(); }

		_disposed = true;
	}

	public void OnActAvailabilityChanged(bool available)
	{
		_actAvailable = available;
		foreach (InlayConfiguration? overlayConfig in Config.Inlays)
		{
			if (overlayConfig is { ActOptimizations: true, Disabled: false })
			{
				if (_actAvailable)
					OverlayAdded?.Invoke(this, overlayConfig);
				else
					OverlayRemoved?.Invoke(this, overlayConfig);
			}
		}
	}

	public void HandleConfigCommand(string rawArgs)
	{
		_open = true;

		// TODO: Add further config handling if required here.
	}

	public void HandleOverlayCommand(string rawArgs)
	{
		string[] args = rawArgs.Split(null as char[], 3, StringSplitOptions.RemoveEmptyEntries);

		// Ensure there's enough arguments
		if (args.Length < 2 || (args[1] != "reload" && args.Length < 3))
		{
			Services.Chat.PrintError("Invalid overlay command. Supported syntax: '[overlayCommandName] [setting] [value]'".Loc());
			return;
		}

		// Find the matching overlay config
		InlayConfiguration? targetConfig = Config.Inlays.Find(overlay => GetOverlayCommandName(overlay) == args[0]);
		if (targetConfig == null)
		{
			Services.Chat.PrintError(
				"Unknown overlay '??'.".Loc(args[0]));
			return;
		}

		switch (args[1])
		{
			case "url":
				CommandSettingString(args[2], ref targetConfig.Url);
				// TODO: This call is duped with imgui handling. DRY.
				NavigateOverlay(targetConfig);
				break;
			case "locked":
				CommandSettingBoolean(args[2], ref targetConfig.Locked);
				break;
			case "hidden":
				CommandSettingBoolean(args[2], ref targetConfig.Hidden);
				break;
			case "typethrough":
				CommandSettingBoolean(args[2], ref targetConfig.TypeThrough);
				break;
			case "fullscreen":
				CommandSettingBoolean(args[2], ref targetConfig.Fullscreen);
				break;
			case "clickthrough":
				CommandSettingBoolean(args[2], ref targetConfig.ClickThrough);
				break;
			// 這三個除了改值還要通知疊加層（與設定頁勾選同一組動作），值沒變就不通知。
			case "muted":
				if (CommandSettingBoolean(args[2], ref targetConfig.Muted))
					UpdateMuteOverlay(targetConfig);
				break;
			case "disabled":
				if (CommandSettingBoolean(args[2], ref targetConfig.Disabled))
					ApplyDisabled(targetConfig);
				break;
			case "act":
				if (CommandSettingBoolean(args[2], ref targetConfig.ActOptimizations))
					ApplyActOptimizations(targetConfig);
				break;
			case "reload":
				ReloadOverlay(targetConfig);
				break;

			default:
				Services.Chat.PrintError(
					"Unknown setting '??. Valid settings are: url,hidden,locked,fullscreen,clickthrough,typethrough,muted,disabled,act.".Loc(args[1]));
				return;
		}

		SaveSettings();
	}

	private void CommandSettingString(string value, ref string target)
	{
		target = value;
	}

	/// <summary>回傳值有沒有變（無效值印錯誤、不改值、回 false）。</summary>
	private bool CommandSettingBoolean(string value, ref bool target)
	{
		bool before = target;
		switch (value)
		{
			case "on":
				target = true;
				break;
			case "off":
				target = false;
				break;
			case "toggle":
				target = !target;
				break;
			default:
				Services.Chat.PrintError(
					"Unknown boolean value '??. Valid values are: on,off,toggle.".Loc(value));
				break;
		}

		return target != before;
	}

	private void ApplyDisabled(InlayConfiguration overlayConfig)
	{
		if (overlayConfig.Disabled)
			OverlayRemoved?.Invoke(this, overlayConfig);
		else
			OverlayAdded?.Invoke(this, overlayConfig);
	}

	private void ApplyActOptimizations(InlayConfiguration overlayConfig)
	{
		if (overlayConfig.Disabled)
			return;

		if (overlayConfig.ActOptimizations)
		{
			if (!_actAvailable)
				OverlayRemoved?.Invoke(this, overlayConfig);
			else
				OverlayAdded?.Invoke(this, overlayConfig);
		}
		else
		{
			OverlayAdded?.Invoke(this, overlayConfig);
		}
	}

	public void HydrateOverlays()
	{
		// Hydrate any overlays in the config
		foreach (InlayConfiguration? overlayConfig in Config.Inlays)
		{
			if (!overlayConfig.Disabled && (!overlayConfig.ActOptimizations || _actAvailable))
			{
				OverlayAdded?.Invoke(this, overlayConfig);
			}
		}
	}

	private InlayConfiguration? AddNewOverlay()
	{
		InlayConfiguration? overlayConfig = new() { Guid = Guid.NewGuid(), Name = "New overlay", Url = "about:blank" };
		Config.Inlays.Add(overlayConfig);
		OverlayAdded?.Invoke(this, overlayConfig);
		SaveSettings();

		return overlayConfig;
	}

	private void NavigateOverlay(InlayConfiguration overlayConfig)
	{
		if (overlayConfig.Url == "") { overlayConfig.Url = "about:blank"; }

		OverlayNavigated?.Invoke(this, overlayConfig);
	}

	private void UpdateZoomOverlay(InlayConfiguration overlayConfig)
	{
		OverlayZoomed?.Invoke(this, overlayConfig);
	}

	private void UpdateMuteOverlay(InlayConfiguration overlayConfig)
	{
		OverlayMuted?.Invoke(this, overlayConfig);
	}

	private void UpdateUserCss(InlayConfiguration overlayConfig)
	{
		OverlayUserCssChanged?.Invoke(this, overlayConfig);
	}

	private void ReloadOverlay(InlayConfiguration overlayConfig) { NavigateOverlay(overlayConfig); }

	private void DebugOverlay(InlayConfiguration overlayConfig)
	{
		OverlayDebugged?.Invoke(this, overlayConfig);
	}

	private void RemoveOverlay(InlayConfiguration overlayConfig)
	{
		OverlayRemoved?.Invoke(this, overlayConfig);
		Config.Inlays.Remove(overlayConfig);
		SaveSettings();
	}

	private void DebouncedSaveSettings()
	{
		_saveDueAt = Environment.TickCount64 + SaveDebounceMs;
	}

	private void SaveIfDue()
	{
		if (_disposed || _saveDueAt == 0 || Environment.TickCount64 < _saveDueAt) { return; }

		SaveSettings();
	}

	private void SaveSettings()
	{
		if (_disposed) { return; }

		_saveDueAt = 0;
		try
		{
			Services.PluginInterface.SavePluginConfig(Config);
		}
		catch (Exception ex)
		{
			// Usually transient (file held open by a reader, antivirus): keep the edit pending and retry.
			_saveDueAt = Environment.TickCount64 + SaveRetryMs;
			// Type only: IO exception messages carry the config file's full local path.
			if (Interlocked.Exchange(ref _saveFailureLogged, 1) == 0)
				Services.PluginLog.Warning($"Saving settings failed ({ex.GetType().Name}); will retry, later failures are not logged.");
		}
	}

	// 遊戲以系統管理員執行時渲染行程不降權（CefHandler 的 do-not-de-elevate）。
	private static readonly bool IsElevated = Environment.IsPrivilegedProcess;

	private static bool IsRemoteUrl(string url)
		=> Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
		   && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
		   && !uri.IsLoopback;

	private string GetOverlayCommandName(InlayConfiguration overlayConfig)
	{
		return Regex.Replace(overlayConfig.Name, @"\s+", "").ToLower();
	}

	public void Render()
	{
		SaveIfDue();

		if (!_open)
		{
			_wasOpen = false;
			return;
		}

		if (!_wasOpen)
		{
			_wasOpen = true;
			_deleteHintUntil = 0;
			if (_selectedOverlay == null && Config.Inlays.Count == 1) { _selectedOverlay = Config.Inlays[0]; }
		}

		// Primary window container
		ImGui.SetNextWindowSizeConstraints(new Vector2(400, 300), new Vector2(9001, 9001));
		ImGuiWindowFlags windowFlags = ImGuiWindowFlags.None
		                               | ImGuiWindowFlags.NoScrollbar
		                               | ImGuiWindowFlags.NoScrollWithMouse
		                               | ImGuiWindowFlags.NoCollapse;
		// ###id keeps the ImGui window identity (and therefore its saved position/size)
		// stable regardless of the displayed language.
		ImGui.Begin("Crossingway Settings".Loc() + "###Crossingway Settings", ref _open, windowFlags);

		RenderPaneSelector();

		// Pane details
		bool dirty = false;
		ImGui.SameLine();
		ImGui.BeginChild("details");
		if (_selectedOverlay == null)
		{
			dirty |= RenderGeneralSettings();
		}
		else
		{
			dirty |= RenderOverlaySettings(_selectedOverlay);
		}

		ImGui.EndChild();

		if (dirty) { DebouncedSaveSettings(); }

		ImGui.End();
	}

	private void RenderPaneSelector()
	{
		// Selector pane
		ImGui.BeginGroup();
		ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0, 0));

		// 16 = Dalamud's stock font size; GetFontSize() already includes GlobalScale.
		float selectorWidth = 100f * ImGui.GetFontSize() / 16f;
		ImGui.BeginChild("panes", new Vector2(selectorWidth, -ImGui.GetFrameHeightWithSpacing()), true);

		// General settings
		if (ImGui.Selectable("General".Loc() + "###General", _selectedOverlay == null))
		{
			_selectedOverlay = null;
		}

		// Overlay selector list
		ImGui.Dummy(new Vector2(0, 5));
		ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.5f);
		ImGui.Text("- Overlays -".Loc());
		ImGui.PopStyleVar();
		foreach (InlayConfiguration? overlayConfig in Config?.Inlays!)
		{
			if (ImGui.Selectable($"{overlayConfig.Name}##{overlayConfig.Guid}", _selectedOverlay == overlayConfig))
			{
				_selectedOverlay = overlayConfig;
			}
		}

		ImGui.EndChild();

		// Selector controls
		ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 0);
		ImGui.PushFont(UiBuilder.IconFont);

		float buttonWidth = selectorWidth / 2;
		if (ImGui.Button(FontAwesomeIcon.Plus.ToIconString(), new Vector2(buttonWidth, 0)))
		{
			_selectedOverlay = AddNewOverlay();
		}

		ImGui.SameLine();
		bool trashDisabled = _selectedOverlay == null;
		bool trashHovered;
		using (ImRaii.Disabled(trashDisabled))
		{
			if (ImGui.Button(FontAwesomeIcon.Trash.ToIconString(), new Vector2(buttonWidth, 0)) && _selectedOverlay != null)
			{
				if (ImGui.GetIO().KeyCtrl)
				{
					InlayConfiguration? toRemove = _selectedOverlay;
					_selectedOverlay = null;
					_deleteHintUntil = 0;
					RemoveOverlay(toRemove);
				}
				else
				{
					_deleteHintUntil = Environment.TickCount64 + DeleteHintMs;
				}
			}

			trashHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
		}

		ImGui.PopFont();
		ImGui.PopStyleVar(2);

		// Drawn after PopFont: inside the icon font the CJK text would not render.
		bool showHint = _deleteHintUntil != 0 && Environment.TickCount64 < _deleteHintUntil;
		if (!showHint) { _deleteHintUntil = 0; }
		if (showHint || trashHovered)
		{
			ImGui.BeginTooltip();
			if (showHint) { ImGui.TextColored(new Vector4(1f, 0.75f, 0.3f, 1f), "Not deleted: Ctrl was not held.".Loc()); }
			if (trashDisabled) { ImGui.TextUnformatted("Select an overlay on the left first.".Loc()); }
			ImGui.TextUnformatted("Hold Ctrl and click to delete (its URL is deleted too; this cannot be undone).".Loc());
			ImGui.EndTooltip();
		}

		ImGui.EndGroup();
	}

	private bool RenderGeneralSettings()
	{
		bool dirty = false;

		ImGui.Text("Select an overlay on the left to edit its settings.".Loc());

		if (ImGui.CollapsingHeader("Command Help".Loc() + "###Command Help"))
		{
			// TODO: If this ever gets more than a few options, should probably colocate help with the defintion. Attributes?
			// The command tokens themselves (/cw config, url/disabled/muted/..., on/off/toggle)
			// are parsed from chat input verbatim - they must stay English, only the prose is localized.
			ImGui.Text("/cw config");
			ImGui.Text("Open this configuration window.".Loc());
			ImGui.Dummy(new Vector2(0, 5));
			ImGui.Text("/cw overlay [overlayCommandName] [setting] [value]");
			ImGui.TextWrapped(
				"Change a setting for an overlay.".Loc() + "\n" +
				"\t" + "overlayCommandName: The overlay to edit. Use the 'Command Name' shown in its config.".Loc() + "\n" +
				"\t" + "setting: Value to change. Accepted settings are:".Loc() + "\n" +
				"\t\turl: string\n" +
				"\t\tdisabled: boolean\n" +
				"\t\tmuted: boolean\n" +
				"\t\tact: boolean\n" +
				"\t\tlocked: boolean\n" +
				"\t\thidden: boolean\n" +
				"\t\ttypethrough: boolean\n" +
				"\t\tclickthrough: boolean\n" +
				"\t\tfullscreen: boolean\n" +
				"\t\treload: -\n" +
				"\t" + "value: Value to set for the setting. Accepted values are:".Loc() + "\n" +
				"\t\t" + "string: any string value".Loc() + "\n\t\t" + "boolean: on, off, toggle".Loc());
		}

		return dirty;
	}

	private bool RenderOverlaySettings(InlayConfiguration overlayConfig)
	{
		bool dirty = false;

		ImGui.PushID(overlayConfig.Guid.ToString());

		dirty |= ImGui.InputText("Name".Loc() + "###Name", ref overlayConfig.Name, 100);

		ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.5f);
		string? commandName = GetOverlayCommandName(overlayConfig);
		ImGui.InputText("Command Name".Loc() + "###Command Name", ref commandName, 100);
		ImGui.PopStyleVar();

		// "URL" left untranslated on purpose: it is the raw address the user types in.
		dirty |= ImGui.InputText("URL", ref overlayConfig.Url, 1000);
		if (ImGui.IsItemDeactivatedAfterEdit()) { NavigateOverlay(overlayConfig); }
		if (IsElevated && IsRemoteUrl(overlayConfig.Url))
		{
			ImGui.TextDisabled("The game is running as administrator, so this web page runs with administrator rights too. Only open sites you trust.".Loc());
		}

		if (ImGui.InputFloat("Zoom".Loc() + "###Zoom", ref overlayConfig.Zoom, 1f, 10f, "%.0f%%"))
		{
			// clamp to allowed range 
			if (overlayConfig.Zoom < 10f)
			{
				overlayConfig.Zoom = 10f;
			}
			else if (overlayConfig.Zoom > 500f)
			{
				overlayConfig.Zoom = 500f;
			}

			dirty = true;

			// notify of zoom change
			UpdateZoomOverlay(overlayConfig);
		}

		if (ImGui.InputFloat("Opacity".Loc() + "###Opacity", ref overlayConfig.Opacity, 1f, 10f, "%.0f%%"))
		{
			// clamp to allowed range 
			if (overlayConfig.Opacity < 10f)
			{
				overlayConfig.Opacity = 10f;
			}
			else if (overlayConfig.Opacity > 100f)
			{
				overlayConfig.Opacity = 100f;
			}

			dirty = true;
		}

		if (ImGui.InputInt("Framerate".Loc() + "###Framerate", ref overlayConfig.Framerate, 1, 10))
		{
			// clamp to allowed range 
			if (overlayConfig.Framerate < 1)
			{
				overlayConfig.Framerate = 1;
			}
			else if (overlayConfig.Framerate > 300)
			{
				overlayConfig.Framerate = 300;
			}

			dirty = true;

			// framerate changes require the recreation of the browser instance
			// TODO: this is ugly as heck, fix once proper IPC is up and running
			OverlayRemoved?.Invoke(this, overlayConfig);
			OverlayAdded?.Invoke(this, overlayConfig);
		}

		ImGui.SetNextItemWidth(100);
		ImGui.Columns(2, "boolInlayOptions", false);

		if (ImGui.Checkbox("Disabled".Loc() + "###Disabled", ref overlayConfig.Disabled))
		{
			ApplyDisabled(overlayConfig);
			dirty = true;
		}

		if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Disables the overlay. Contrary to just hiding it this setting will stop it from ever being created.".Loc()); }

		ImGui.NextColumn();
		ImGui.NextColumn();


		if (ImGui.Checkbox("Muted".Loc() + "###Muted", ref overlayConfig.Muted))
		{
			UpdateMuteOverlay(overlayConfig);
			dirty = true;
		}

		if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Enables or disables audio playback.".Loc()); }

		ImGui.NextColumn();

		if (ImGui.Checkbox("ACT/IINACT optimizations".Loc() + "###ACT/IINACT optimizations", ref overlayConfig.ActOptimizations))
		{
			ApplyActOptimizations(overlayConfig);
			dirty = true;
		}

		if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Enables ACT/IINACT specific optimizations. This will automatically disable the overlay if ACT/IINACT is not running.\n\nNOTE: This does NOT disable the overlay if the websocket is not reporting data.".Loc()); }

		ImGui.NextColumn();

		bool lockedImplicit = overlayConfig.ClickThrough || overlayConfig.Fullscreen;
		if (lockedImplicit) { ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.5f); }

		bool true_ = true;
		bool implicit_ = lockedImplicit;
		dirty |= ImGui.Checkbox("Locked".Loc() + "###Locked", ref implicit_ ? ref true_ : ref overlayConfig.Locked);
		if (lockedImplicit) { ImGui.PopStyleVar(); }

		if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Prevent the overlay from being resized or moved. This is implicitly set by Click Through and Fullscreen.".Loc()); }

		ImGui.NextColumn();

		dirty |= ImGui.Checkbox("Hidden".Loc() + "###Hidden", ref overlayConfig.Hidden);
		if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Hide the overlay. This does not stop the overlay from executing, only from being displayed.".Loc()); }

		ImGui.NextColumn();

		bool typeThroughImplicit = overlayConfig.ClickThrough;
		if (typeThroughImplicit) { ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0.5f); }

		dirty |= ImGui.Checkbox("Type Through".Loc() + "###Type Through", ref typeThroughImplicit ? ref true_ : ref overlayConfig.TypeThrough);
		if (typeThroughImplicit) { ImGui.PopStyleVar(); }

		if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Prevent the overlay from intercepting any keyboard events. Implicitly set by Click Through.".Loc()); }

		ImGui.NextColumn();

		dirty |= ImGui.Checkbox("Click Through".Loc() + "###Click Through", ref overlayConfig.ClickThrough);
		if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Prevent the overlay from intercepting any mouse events. Implicitly sets Locked and Type Through.".Loc()); }

		ImGui.NextColumn();

		dirty |= ImGui.Checkbox("Hide out of combat".Loc() + "###Hide out of combat", ref overlayConfig.HideOutOfCombat);
		if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Hide this overlay when out-of-combat.".Loc()); }

		ImGui.NextColumn();

		dirty |= ImGui.Checkbox("Hide in PvP".Loc() + "###Hide in PvP", ref overlayConfig.HideInPvP);
		if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Hide this overlay when in a PvP area.".Loc()); }

		ImGui.NextColumn();

		bool hideDelayDisabled = !overlayConfig.HideOutOfCombat;
		using (ImRaii.Disabled(hideDelayDisabled))
		{
			dirty |= ImGui.InputInt("Hide Delay".Loc() + "###Hide Delay", ref overlayConfig.HideDelay);
		}

		if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
		{
			string tip = "Delay to hide overlay when out-of-combat in seconds.".Loc();
			if (hideDelayDisabled) { tip += "\n" + "Only used when \"Hide out of combat\" is checked.".Loc(); }
			ImGui.SetTooltip(tip);
		}

		ImGui.Columns(1);

		ImGui.NewLine();
		if (ImGui.CollapsingHeader("Experimental / Unsupported".Loc() + "###Experimental / Unsupported"))
		{
			ImGui.NewLine();
			dirty |= ImGui.Checkbox("Fullscreen".Loc() + "###Fullscreen", ref overlayConfig.Fullscreen);
			ImGui.NewLine();
			if (ImGui.IsItemHovered()) { ImGui.SetTooltip("Automatically makes this overlay cover the entire screen when enabled.".Loc()); }

			ImGui.Text("Custom CSS code:".Loc());
			if (ImGui.InputTextMultiline("Custom CSS code".Loc() + "###Custom CSS code", ref overlayConfig.CustomCss, 1000000,
				    new Vector2(-1, ImGui.GetTextLineHeight() * 10)))
			{
				dirty = true;
			}

			if (ImGui.IsItemDeactivatedAfterEdit()) { UpdateUserCss(overlayConfig); }
		}

		ImGui.NewLine();
		if (ImGui.Button("Reload".Loc() + "###Reload")) { ReloadOverlay(overlayConfig); }

		ImGui.SameLine();
		if (ImGui.Button("Open Dev Tools".Loc() + "###Open Dev Tools")) { DebugOverlay(overlayConfig); }

		ImGui.PopID();

		return dirty;
	}
}