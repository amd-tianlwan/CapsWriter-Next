using static CapsWriter.Platform.Native;

namespace CapsWriter.Platform.Input;

/// <summary>
/// Low-level keyboard and mouse hooks on a dedicated thread with its own message loop. The callbacks run on that
/// thread and decide synchronously whether to block an event, so they must return quickly (Windows silently drops
/// hooks that exceed LowLevelHooksTimeout).
/// </summary>
public sealed unsafe class InputHook : IDisposable
{
    private const int VkPacket = 0xE7;

    private readonly bool _mouse;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private HookProc? _keyboardProc, _mouseProc;
    private nint _keyboardHook, _mouseHook;
    private uint _threadId;

    /// <summary>(virtual-key code, is key down) → true to block the event.</summary>
    public Func<int, bool, bool>? KeyHandler { get; set; }

    /// <summary>(side button 1 or 2, is button down) → true to block the event.</summary>
    public Func<int, bool, bool>? MouseHandler { get; set; }

    public Action<string>? Log { get; set; }

    public InputHook(bool mouse)
    {
        _mouse = mouse;
        _thread = new Thread(Run) { IsBackground = true, Name = "input-hook", Priority = ThreadPriority.Highest };
    }

    public bool MouseHooked => _mouse;

    public void Start()
    {
        _thread.Start();
        _started.Wait();
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        var module = GetModuleHandleW(null);
        _keyboardProc = KeyboardProc;
        _keyboardHook = SetWindowsHookExW(WH_KEYBOARD_LL, _keyboardProc, module, 0);
        if (_keyboardHook == 0)
            Log?.Invoke($"Keyboard hook failed (error {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()})");
        if (_mouse)
        {
            _mouseProc = MouseProc;
            _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseProc, module, 0);
            if (_mouseHook == 0)
                Log?.Invoke($"Mouse hook failed (error {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()})");
        }
        _started.Set();

        while (GetMessageW(out _, 0, 0, 0) > 0)
        {
        }

        if (_keyboardHook != 0)
            UnhookWindowsHookEx(_keyboardHook);
        if (_mouseHook != 0)
            UnhookWindowsHookEx(_mouseHook);
    }

    private nint KeyboardProc(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && KeyHandler is { } handler)
        {
            var data = (KBDLLHOOKSTRUCT*)lParam;
            int msg = (int)wParam;
            bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            bool up = msg is WM_KEYUP or WM_SYSKEYUP;
            if ((down || up) && data->dwExtraInfo != InjectedMarker && data->vkCode != VkPacket)
            {
                try
                {
                    if (handler((int)data->vkCode, down))
                        return 1;
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"Key handler failed: {ex.Message}");
                }
            }
        }
        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    private nint MouseProc(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && MouseHandler is { } handler)
        {
            int msg = (int)wParam;
            if (msg is WM_XBUTTONDOWN or WM_XBUTTONUP)
            {
                var data = (MSLLHOOKSTRUCT*)lParam;
                if (data->dwExtraInfo != InjectedMarker)
                {
                    int button = (int)((data->mouseData >> 16) & 0xFFFF);
                    try
                    {
                        if (handler(button, msg == WM_XBUTTONDOWN))
                            return 1;
                    }
                    catch (Exception ex)
                    {
                        Log?.Invoke($"Mouse handler failed: {ex.Message}");
                    }
                }
            }
        }
        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_threadId != 0)
            PostThreadMessageW(_threadId, WM_QUIT, 0, 0);
        if (_thread.IsAlive)
            _thread.Join(TimeSpan.FromSeconds(2));
        _started.Dispose();
    }
}
