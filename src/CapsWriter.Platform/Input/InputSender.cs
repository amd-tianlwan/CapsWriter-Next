using System.Runtime.InteropServices;
using CapsWriter.Core.Input;
using static CapsWriter.Platform.Native;

namespace CapsWriter.Platform.Input;

/// <summary>Synthesized keyboard and mouse input. Everything is tagged so this app's own hook ignores it.</summary>
public static class InputSender
{
    internal readonly record struct ReplayEvent(int Code, bool Up, bool Mouse = false);

    private const int VkReturn = 0x0D, VkBack = 0x08, VkShift = 0x10, VkControl = 0x11, VkV = 0x56, VkC = 0x43;
    private const int BatchSize = 128;
    private static readonly int InputSize = Marshal.SizeOf<INPUT>();
    private static readonly (ModifierKeys Modifier, int Vk)[] ReplayModifiers =
    [
        (ModifierKeys.Ctrl, 0xA2), (ModifierKeys.Shift, 0xA0),
        (ModifierKeys.Alt, 0xA4), (ModifierKeys.Win, 0x5B),
    ];

    private static INPUT KeyInput(int vk, bool up)
    {
        uint flags = up ? KEYEVENTF_KEYUP : 0;
        if (KeyNames.IsExtendedVk(vk))
            flags |= KEYEVENTF_EXTENDEDKEY;
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = (ushort)vk,
                    wScan = (ushort)MapVirtualKeyW((uint)vk, 0),
                    dwFlags = flags,
                    dwExtraInfo = InjectedMarker,
                },
            },
        };
    }

    private static INPUT UnicodeInput(char c, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wScan = c,
                dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0),
                dwExtraInfo = InjectedMarker,
            },
        },
    };

    private static void Send(List<INPUT> inputs)
    {
        for (int i = 0; i < inputs.Count; i += BatchSize)
        {
            var batch = inputs.GetRange(i, Math.Min(BatchSize, inputs.Count - i)).ToArray();
            SendInput((uint)batch.Length, batch, InputSize);
        }
    }

    public static void TapKey(int vk) => Send([KeyInput(vk, false), KeyInput(vk, true)]);

    internal static IReadOnlyList<ReplayEvent> PlanReplay(KeyChord chord, ModifierKeys heldModifiers)
    {
        int code = chord.IsMouse ? chord.Key == "x1" ? 1 : 2 : KeyNames.ToVk(chord.Key);
        if (code <= 0)
            return [];
        var inputs = new List<ReplayEvent>();
        var pressed = new List<int>();
        foreach (var (modifier, vk) in ReplayModifiers)
        {
            if ((chord.Modifiers & modifier) != 0 && (heldModifiers & modifier) == 0)
            {
                inputs.Add(new(vk, false));
                pressed.Add(vk);
            }
        }
        inputs.Add(new(code, false, chord.IsMouse));
        inputs.Add(new(code, true, chord.IsMouse));
        // Release only modifiers synthesized here; the user may still be holding either physical side.
        for (int i = pressed.Count - 1; i >= 0; i--)
            inputs.Add(new(pressed[i], true));
        return inputs;
    }

    internal static void ReemitChord(KeyChord chord)
    {
        var inputs = new List<INPUT>();
        foreach (var item in PlanReplay(chord, CurrentModifiers()))
        {
            inputs.Add(item.Mouse
                ? new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new InputUnion
                    {
                        mi = new MOUSEINPUT
                        {
                            mouseData = item.Code == 1 ? (uint)XBUTTON1 : XBUTTON2,
                            dwFlags = item.Up ? MOUSEEVENTF_XUP : MOUSEEVENTF_XDOWN,
                            dwExtraInfo = InjectedMarker,
                        },
                    },
                }
                : KeyInput(item.Code, item.Up));
        }
        Send(inputs);
    }

    /// <summary>Presses the keys in order and releases them in reverse, e.g. Ctrl+V.</summary>
    public static void Chord(params int[] vks)
    {
        var inputs = new List<INPUT>();
        foreach (var vk in vks)
            inputs.Add(KeyInput(vk, false));
        for (int i = vks.Length - 1; i >= 0; i--)
            inputs.Add(KeyInput(vks[i], true));
        Send(inputs);
    }

    public static void Paste() => Chord(VkControl, VkV);

    /// <summary>Ctrl+C with the held modifiers released first, so Shift of a Shift + key hotkey does not make it Ctrl+Shift+C.</summary>
    public static void Copy()
    {
        ReleaseHeldModifiers();
        Chord(VkControl, VkC);
    }

    /// <summary>The standard copy shortcut that editor Vim extensions do not treat as leaving insert mode.</summary>
    public static void CopyAlternative()
    {
        ReleaseHeldModifiers();
        Chord(VkControl, 0x2D);
    }

    /// <summary>The matching standard paste shortcut for editor controls that intercept Ctrl+V.</summary>
    public static void PasteAlternative()
    {
        ReleaseHeldModifiers();
        Chord(0x10, 0x2D);
    }

    /// <summary>Ctrl+V with the held modifiers released first.</summary>
    public static void PasteReleased()
    {
        ReleaseHeldModifiers();
        Paste();
    }

    /// <summary>Ctrl+Shift+V with the held modifiers released first: paste in terminals that keep Ctrl+V for the program inside.</summary>
    public static void PasteShiftReleased()
    {
        ReleaseHeldModifiers();
        Chord(VkControl, VkShift, VkV);
    }

    public static void Enter() => TapKey(VkReturn);

    public static void MouseSideClick(int button)
    {
        uint data = button == 1 ? (uint)XBUTTON1 : XBUTTON2;
        INPUT Make(uint flags) => new()
        {
            type = INPUT_MOUSE,
            u = new InputUnion { mi = new MOUSEINPUT { mouseData = data, dwFlags = flags, dwExtraInfo = InjectedMarker } },
        };
        var inputs = new[] { Make(MOUSEEVENTF_XDOWN), Make(MOUSEEVENTF_XUP) };
        SendInput(2, inputs, InputSize);
    }

    /// <summary>
    /// Types text as Unicode key events (the old keyboard.write behaviour): newlines become Enter, everything else is
    /// sent as characters, so the active input method does not interfere. Held modifiers are released first so a
    /// still-pressed Ctrl or Alt cannot turn the characters into shortcuts.
    /// </summary>
    public static void TypeText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        ReleaseHeldModifiers();
        text = text.Replace("\r\n", "\n");
        var inputs = new List<INPUT>(text.Length * 2);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\n')
            {
                inputs.Add(KeyInput(VkReturn, false));
                inputs.Add(KeyInput(VkReturn, true));
            }
            else if (c == '\b')
            {
                inputs.Add(KeyInput(VkBack, false));
                inputs.Add(KeyInput(VkBack, true));
            }
            else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                char lo = text[++i];
                inputs.Add(UnicodeInput(c, false));
                inputs.Add(UnicodeInput(lo, false));
                inputs.Add(UnicodeInput(c, true));
                inputs.Add(UnicodeInput(lo, true));
            }
            else
            {
                inputs.Add(UnicodeInput(c, false));
                inputs.Add(UnicodeInput(c, true));
            }
        }
        Send(inputs);
    }

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static void ReleaseHeldModifiers()
    {
        var inputs = new List<INPUT>();
        bool alt = IsDown(0xA4) || IsDown(0xA5);
        if (alt)
        {
            // A lone Alt release would open the window menu; an unassigned key in between prevents that.
            inputs.Add(KeyInput(0xE8, false));
            inputs.Add(KeyInput(0xE8, true));
        }
        foreach (var vk in new[] { 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C, 0xA0, 0xA1 })
        {
            if (IsDown(vk))
                inputs.Add(KeyInput(vk, true));
        }
        if (inputs.Count > 0)
            Send(inputs);
    }

    public static ModifierKeys CurrentModifiers()
    {
        var mods = ModifierKeys.None;
        if (IsDown(0x11)) mods |= ModifierKeys.Ctrl;
        if (IsDown(0x10)) mods |= ModifierKeys.Shift;
        if (IsDown(0x12)) mods |= ModifierKeys.Alt;
        if (IsDown(0x5B) || IsDown(0x5C)) mods |= ModifierKeys.Win;
        return mods;
    }
}
