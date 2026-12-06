using Crossingway.Common.Ipc;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace Crossingway;

internal class Overlay : IDisposable
{
	private readonly InlayConfiguration _overlayConfig;

	private readonly RenderProcess _renderProcess;
	private bool _captureCursor;
	private ImGuiMouseCursor _cursor;

	private bool _mouseInWindow;

	private bool _resizing;
	private long _resizeSentAt;
	// 送出 NewOverlay／ResizeOverlay 後這麼久沒收到材質，就當請求遺失，重建這個疊加層。
	private const long ResizeTimeoutMs = 3000;
	private const int MaxResizeTimeouts = 3;
	private int _resizeTimeouts;
	// 渲染行程重啟（崩潰、重新就緒）時由別的執行緒立起；繪製執行緒下一幀才歸零大小狀態並重送。
	private volatile bool _resetPending;
	private readonly EventHandler _onCrashed;
	private Vector2 _size;
	private bool _hasRenderError = false;
	private SharedTextureHandler? _textureHandler;
	private Exception? _textureRenderException;
	private bool _windowFocused;
	private long _timeLastInCombat;
	private ISharedImmediateTexture? _texErrorIcon;

	private readonly bool _isPopup;
	private Vector2 _popupInitialSize;

	public event EventHandler? PopupClosed;
	public string ConfigName => _overlayConfig.Name;
	public bool IsPopup => _isPopup;

	public Overlay(RenderProcess renderProcess, InlayConfiguration overlayConfig, string pluginDir, bool isPopup = false, int popupWidth = 0, int popupHeight = 0)
	{
		_renderProcess = renderProcess;
		_onCrashed = (_, _) => _resetPending = true;
		_renderProcess.Crashed += _onCrashed;

		_overlayConfig = overlayConfig;
		_texErrorIcon = Services.TextureProvider.GetFromFile(Path.Combine(pluginDir, "dead.png"));
		_isPopup = isPopup;
		_popupInitialSize = new Vector2(
			popupWidth > 0 ? popupWidth : 800,
			popupHeight > 0 ? popupHeight : 600
		);
	}

	public Guid RenderGuid => _overlayConfig.Guid;

	public void Dispose()
	{
		_renderProcess.Crashed -= _onCrashed;
		_textureHandler?.Dispose();
		_textureHandler = null;
		_ = _renderProcess.Rpc?.RemoveOverlay(RenderGuid);
	}

	/// <summary>渲染行程剛就緒：還沒拿到材質的疊加層下一幀重送 NewOverlay。任何執行緒都可呼叫。</summary>
	public void RequestResendIfPending()
	{
		if (_resizing || _hasRenderError)
			_resetPending = true;
	}

	public void Navigate(string newUrl)
	{
		_ = _renderProcess.Rpc?.Navigate(RenderGuid, newUrl);
	}

	public void InjectUserCss(string css)
	{
		_ = _renderProcess.Rpc?.InjectUserCss(RenderGuid, css);
	}

	public void Zoom(float zoom)
	{
		_ = _renderProcess.Rpc?.Zoom(RenderGuid, zoom);
	}

	public void Mute(bool mute)
	{
		_ = _renderProcess.Rpc?.Mute(RenderGuid, mute);
	}

	public void Debug()
	{
		_ = _renderProcess.Rpc?.Debug(RenderGuid);
	}

	public void SetCursor(Cursor cursor)
	{
		_captureCursor = cursor != Cursor.CrossingwayNoCapture;
		_cursor = DecodeCursor(cursor);
	}

	public (bool, long) WndProcMessage(WindowsMessage msg, ulong wParam, long lParam)
	{
		if (msg == WindowsMessage.WM_LBUTTONDOWN)
		{
			// this message is only generated when someone clicked on an non ImGui window, meaning we want to loose focus here
			_windowFocused = false;
		}

		// Bail if we're not focused or we're typethrough
		// TODO: Revisit the focus check for UI stuff, might not hold
		if (!_windowFocused || _overlayConfig.TypeThrough) { return (false, 0); }

		KeyEventType? eventType = msg switch
		{
			WindowsMessage.WM_KEYDOWN => KeyEventType.KeyDown,
			WindowsMessage.WM_SYSKEYDOWN => KeyEventType.KeyDown,
			WindowsMessage.WM_KEYUP => KeyEventType.KeyUp,
			WindowsMessage.WM_SYSKEYUP => KeyEventType.KeyUp,
			WindowsMessage.WM_CHAR => KeyEventType.Character,
			WindowsMessage.WM_SYSCHAR => KeyEventType.Character,
			_ => null
		};

		// If the event isn't something we're tracking, bail early with no capture
		if (eventType == null) { return (false, 0); }

		_ = _renderProcess.Rpc?.KeyEvent(RenderGuid, (int)msg, (int)wParam, (int)lParam);

		// We've handled the input, signal. For these message types, `0` signals a capture.
		return (true, 0);
	}

	public void Render()
	{
		if (_resetPending)
		{
			_resetPending = false;
			_size = Vector2.Zero;
			_resizing = false;
			_resizeTimeouts = 0;
			_hasRenderError = true;
		}

		if (_overlayConfig.Hidden || _overlayConfig.Disabled || HiddenByCombatFlags() ||
		    (_overlayConfig.HideInPvP && Services.ClientState.IsPvP))
		{
			_mouseInWindow = false;
			// 看不見的疊加層不能繼續攔鍵盤（焦點只在畫的時候才會被點掉）。
			_windowFocused = false;
			return;
		}

		if (_isPopup)
		{
			// Set initial size only on the first frame (before _size is known)
			// 網頁給的尺寸夾到遊戲畫面大小以內（太大的材質渲染端建不起來）。
			if (_size == Vector2.Zero)
				ImGui.SetNextWindowSize(Vector2.Min(_popupInitialSize, ImGui.GetMainViewport().Size), ImGuiCond.Always);

			bool open = true;
			ImGui.Begin($"{_overlayConfig.Name}###{_overlayConfig.Guid}", ref open,
				ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);

			if (!open)
			{
				ImGui.End();
				PopupClosed?.Invoke(this, EventArgs.Empty);
				return;
			}
		}
		else
		{
			ImGui.SetNextWindowSize(new Vector2(640, 480), ImGuiCond.FirstUseEver);
			ImGui.Begin($"{_overlayConfig.Name}###{_overlayConfig.Guid}", GetWindowFlags());

			if (_overlayConfig.Fullscreen)
			{
				var screen = ImGui.GetMainViewport();

				// ImGui always leaves a 1px transparent border around the window, so we need to account for that.
				var fsPos = new Vector2(screen.WorkPos.X - 1, screen.WorkPos.Y - 1);
				var fsSize = new Vector2(screen.Size.X + 2 - fsPos.X, screen.Size.Y + 2 - fsPos.Y);

				if (ImGui.GetWindowPos() != fsPos)
				{
					ImGui.SetWindowPos(fsPos, ImGuiCond.Always);
				}

				if (_size.X != fsSize.X || _size.Y != fsSize.Y)
				{
					ImGui.SetWindowSize(fsSize, ImGuiCond.Always);
				}
			}
		}

		// Begin 之後一律 End：中途擲例外也不能把視窗留在 ImGui 堆疊上（直接掛 UiBuilder.Draw，沒人回收）。
		try
		{
			RenderContents();
		}
		finally
		{
			ImGui.End();
		}
	}

	private void RenderContents()
	{
		HandleWindowSize();

		// TODO: Crossingway.Renderer can take some time to spin up properly, should add a loading state.
		if (_textureHandler != null && !_hasRenderError)
		{
			HandleMouseEvent();

			ImGui.PushStyleVar(ImGuiStyleVar.Alpha, _overlayConfig.Opacity / 100f);
			try
			{
				_textureHandler.Render();
			}
			finally
			{
				ImGui.PopStyleVar();
			}
		}
		else
		{
			if (_texErrorIcon is not null)
			{
				float lineHeight = ImGui.GetTextLineHeight();
				float size = float.Min(_size.X - lineHeight * 3, _size.Y - lineHeight * 3);
				ImGui.NewLine();
				ImGuiHelpers.CenterCursorFor(size);
				ImGui.Image(_texErrorIcon.GetWrapOrEmpty().Handle, new Vector2(size, size));

				ImGui.PushStyleColor(ImGuiCol.Text, 0xFF0000FF);
				if (_textureRenderException is not null)
				{
					ImGuiHelpers.CenteredText("An error occured while building the browser overlay texture:");
					ImGuiHelpers.CenteredText(_textureRenderException.ToString());
				}
				else
				{
					ImGuiHelpers.CenteredText("An error occured while building the browser overlay texture. Check the log for more details.");
				}

				ImGui.PopStyleColor();
			}
		}
	}

	private ImGuiWindowFlags GetWindowFlags()
	{
		ImGuiWindowFlags flags = ImGuiWindowFlags.None
		                         | ImGuiWindowFlags.NoTitleBar
		                         | ImGuiWindowFlags.NoCollapse
		                         | ImGuiWindowFlags.NoScrollbar
		                         | ImGuiWindowFlags.NoScrollWithMouse
		                         | ImGuiWindowFlags.NoBringToFrontOnFocus
		                         | ImGuiWindowFlags.NoFocusOnAppearing;

		// ClickThrough / fullscreen is implicitly locked
		bool locked = _overlayConfig.Locked || _overlayConfig.ClickThrough || _overlayConfig.Fullscreen;

		if (locked)
		{
			flags |= ImGuiWindowFlags.None
			         | ImGuiWindowFlags.NoMove
			         | ImGuiWindowFlags.NoResize
			         | ImGuiWindowFlags.NoBackground;
		}

		// Disable mouse inputs when overlay has no texture yet (prevents blank overlay from
		// stealing ImGui focus and consuming WndProc keyboard events from settings panel)
		if (_overlayConfig.ClickThrough || (!_captureCursor && locked) || _textureHandler == null)
		{
			flags |= ImGuiWindowFlags.NoMouseInputs | ImGuiWindowFlags.NoNav;
		}

		// don't think user wants a background when they decrease opacity
		if (_overlayConfig.Opacity < 100f)
			flags |= ImGuiWindowFlags.NoBackground;

		return flags;
	}

	public void SetTexture(IntPtr handle) => ReplaceTexture(() => new SharedTextureHandler(handle));

	public void SetSharedMemoryTexture(string sharedMemName, int width, int height)
		=> ReplaceTexture(() => new SharedTextureHandler(sharedMemName, width, height));

	/// <summary>先建新的，再換欄位、釋放舊的；建失敗就清成 null 並顯示錯誤，絕不留著已釋放的舊材質。</summary>
	private void ReplaceTexture(Func<SharedTextureHandler> create)
	{
		_resizing = false;

		SharedTextureHandler? created = null;
		try
		{
			created = create();
			_textureRenderException = null;
		}
		catch (Exception e) { _textureRenderException = e; }

		SharedTextureHandler? oldTextureHandler = _textureHandler;
		_textureHandler = created;
		_hasRenderError = created == null;
		_resizeTimeouts = 0;
		oldTextureHandler?.Dispose();
	}

	private void HandleMouseEvent()
	{
		// Render proc won't be ready on first boot
		// Totally skip mouse handling for click through overlays, as well
		if (_renderProcess == null || _overlayConfig.ClickThrough) { return; }

		ImGuiIOPtr io = ImGui.GetIO();
		Vector2 windowPos = ImGui.GetWindowPos();
		Vector2 mousePos = io.MousePos - windowPos - ImGui.GetWindowContentRegionMin();

		// Generally we want to use IsWindowHovered for hit checking, as it takes z-stacking into account -
		// but when cursor isn't being actively captured, imgui will always return false - so fall back
		// so a slightly more naive hover check, just to maintain a bit of flood prevention.
		// TODO: Need to test how this will handle overlaps... fully transparent _shouldn't_ be accepting
		//       clicks so shouuulllddd beee fineee???
		bool hovered = _captureCursor
			? ImGui.IsWindowHovered()
			: ImGui.IsMouseHoveringRect(windowPos, windowPos + ImGui.GetWindowSize());

		// manage focus
		MouseButton down = EncodeMouseButtons(io.MouseClicked);
		MouseButton double_ = EncodeMouseButtons(io.MouseDoubleClicked);
		MouseButton up = EncodeMouseButtons(io.MouseReleased);
		float wheelX = io.MouseWheelH;
		float wheelY = io.MouseWheel;
		if (down.HasFlag(MouseButton.Primary) || down.HasFlag(MouseButton.Secondary) || down.HasFlag(MouseButton.Tertiary))
		{
			_windowFocused = _mouseInWindow;
		}

		// If the cursor is outside the window, send a final mouse leave then noop
		if (!hovered)
		{
			if (_mouseInWindow)
			{
				_mouseInWindow = false;
				_ = _renderProcess.Rpc?.MouseButton(new MouseButtonMessage() {Guid = RenderGuid.ToByteArray(), X = (int)mousePos.X, Y = (int)mousePos.Y, Leaving = true});
			}

			return;
		}

		_mouseInWindow = true;

		ImGui.SetMouseCursor(_cursor);

		// If the event boils down to no change, bail before sending
		if (io.MouseDelta == Vector2.Zero && down == MouseButton.None && double_ == MouseButton.None && up == MouseButton.None && wheelX == 0 && wheelY == 0)
		{
			return;
		}

		InputModifier modifier = InputModifier.None;
		if (io.KeyShift) { modifier |= InputModifier.Shift; }

		if (io.KeyCtrl) { modifier |= InputModifier.Control; }

		if (io.KeyAlt) { modifier |= InputModifier.Alt; }

		// TODO: Either this or the entire handler function should be asynchronous so we're not blocking the entire draw thread
		_ = _renderProcess.Rpc?.MouseButton(new MouseButtonMessage()
		{
			Guid = RenderGuid.ToByteArray(),
			X = mousePos.X,
			Y = mousePos.Y,
			Down = down,
			Double = double_,
			Up = up,
			WheelX = wheelX,
			WheelY = wheelY,
			Modifier = modifier
		});
	}

	private void HandleWindowSize()
	{
		Vector2 currentSize = ImGui.GetWindowContentRegionMax() - ImGui.GetWindowContentRegionMin();
		if (_resizing && _resizeTimeouts < MaxResizeTimeouts && Environment.TickCount64 - _resizeSentAt > ResizeTimeoutMs
		    && _renderProcess.Rpc is not null)
		{
			// 渲染行程沒回材質（請求遺失、行程中途重啟、它那邊建材質失敗）：重建這個疊加層，連續幾次都沒回就放棄（留錯誤圖）。
			_resizeTimeouts++;
			Services.PluginLog.Information($"Overlay {_overlayConfig.Name}: no texture {ResizeTimeoutMs} ms after a size request; recreating it ({_resizeTimeouts}/{MaxResizeTimeouts}).");
			_resizing = false;
			_size = Vector2.Zero;
		}

		if (currentSize == _size || _resizing) { return; }

		if (_size == Vector2.Zero)
		{
			_ = _renderProcess.Rpc?.NewOverlay(new NewOverlayMessage()
			{
				Guid = RenderGuid.ToByteArray(),
				Id = _overlayConfig.Name,
				Url = _overlayConfig.Url,
				Width = (int)currentSize.X,
				Height = (int)currentSize.Y,
				Zoom = _overlayConfig.Zoom,
				Framerate = _overlayConfig.Framerate,
				Muted = _overlayConfig.Muted,
				CustomCss = _overlayConfig.CustomCss
			});
		}
		else
		{
			_ = _renderProcess.Rpc?.ResizeOverlay(RenderGuid, (int)currentSize.X, (int)currentSize.Y);
		}

		_resizing = true;
		_resizeSentAt = Environment.TickCount64;
		_size = currentSize;
	}

	#region serde

	private MouseButton EncodeMouseButtons(Span<bool> buttons)
	{
		MouseButton result = MouseButton.None;
		if (buttons[0]) { result |= MouseButton.Primary; }

		if (buttons[1]) { result |= MouseButton.Secondary; }

		if (buttons[2]) { result |= MouseButton.Tertiary; }

		if (buttons[3]) { result |= MouseButton.Fourth; }

		if (buttons[4]) { result |= MouseButton.Fifth; }

		return result;
	}

	private ImGuiMouseCursor DecodeCursor(Cursor cursor)
	{
		// ngl kinda disappointed at the lack of options here
		switch (cursor)
		{
			case Cursor.Default: return ImGuiMouseCursor.Arrow;
			case Cursor.None: return ImGuiMouseCursor.None;
			case Cursor.Pointer: return ImGuiMouseCursor.Hand;

			case Cursor.Text:
			case Cursor.VerticalText:
				return ImGuiMouseCursor.TextInput;

			case Cursor.NResize:
			case Cursor.SResize:
			case Cursor.NsResize:
				return ImGuiMouseCursor.ResizeNs;

			case Cursor.EResize:
			case Cursor.WResize:
			case Cursor.EwResize:
				return ImGuiMouseCursor.ResizeEw;

			case Cursor.NeResize:
			case Cursor.SwResize:
			case Cursor.NeswResize:
				return ImGuiMouseCursor.ResizeNesw;

			case Cursor.NwResize:
			case Cursor.SeResize:
			case Cursor.NwseResize:
				return ImGuiMouseCursor.ResizeNwse;
		}

		return ImGuiMouseCursor.Arrow;
	}

	private bool HiddenByCombatFlags()
	{
		if (!_overlayConfig.HideOutOfCombat)
		{
			return false;
		}

		if (Services.ObjectTable.LocalPlayer == null)
		{
			return true;
		}

		if (Services.ObjectTable.LocalPlayer.StatusFlags.HasFlag(StatusFlags.InCombat))
		{
			_timeLastInCombat = DateTimeOffset.Now.ToUnixTimeMilliseconds();
			return false;
		}

		if (!Services.ObjectTable.LocalPlayer.StatusFlags.HasFlag(StatusFlags.InCombat) && _overlayConfig.HideDelay > 0)
		{
			return DateTimeOffset.Now.ToUnixTimeMilliseconds() >= _timeLastInCombat + (_overlayConfig.HideDelay * 1000);
		}

		return true;
	}

	#endregion
}