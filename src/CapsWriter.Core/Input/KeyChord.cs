namespace CapsWriter.Core.Input;

[Flags]
public enum ModifierKeys
{
    None = 0,
    Ctrl = 1,
    Shift = 2,
    Alt = 4,
    Win = 8,
}

/// <summary>
/// A hotkey: an optional set of modifiers plus one key or mouse side button. Key names follow the old app
/// (pynput names such as "alt_gr", "caps_lock", "f8", "x2"); combinations are written "ctrl+space".
/// </summary>
public sealed record KeyChord(ModifierKeys Modifiers, string Key)
{
    public bool IsMouse => Key is "x1" or "x2";

    /// <summary>Lock keys whose state the key press itself toggles.</summary>
    public bool IsToggleKey => Key is "caps_lock" or "num_lock" or "scroll_lock";

    public static KeyChord? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var parts = text.Trim().ToLowerInvariant().Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return null;
        var mods = ModifierKeys.None;
        foreach (var p in parts[..^1])
        {
            mods |= p switch
            {
                "ctrl" or "control" => ModifierKeys.Ctrl,
                "shift" => ModifierKeys.Shift,
                "alt" => ModifierKeys.Alt,
                "win" or "cmd" or "super" => ModifierKeys.Win,
                _ => throw new FormatException($"unknown modifier \"{p}\""),
            };
        }
        var key = KeyNames.Normalize(parts[^1]);
        if (key is null)
            return null;
        return new KeyChord(mods, key);
    }

    public static bool TryParse(string? text, out KeyChord? chord)
    {
        try
        {
            chord = Parse(text);
            return chord is not null;
        }
        catch (FormatException)
        {
            chord = null;
            return false;
        }
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Ctrl)) parts.Add("ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("shift");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("alt");
        if (Modifiers.HasFlag(ModifierKeys.Win)) parts.Add("win");
        parts.Add(Key);
        return string.Join("+", parts);
    }

    public string DisplayName
    {
        get
        {
            var parts = new List<string>();
            if (Modifiers.HasFlag(ModifierKeys.Ctrl)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
            if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(ModifierKeys.Win)) parts.Add("Win");
            parts.Add(KeyNames.Display(Key));
            return string.Join(" + ", parts);
        }
    }
}

/// <summary>Virtual-key codes and the old app's key names.</summary>
public static class KeyNames
{
    private static readonly (string Name, int Vk, string Display)[] Special =
    [
        ("alt_l", 0xA4, "左 Alt"), ("alt_gr", 0xA5, "右 Alt"),
        ("ctrl_l", 0xA2, "左 Ctrl"), ("ctrl_r", 0xA3, "右 Ctrl"),
        ("shift", 0xA0, "左 Shift"), ("shift_r", 0xA1, "右 Shift"),
        ("cmd", 0x5B, "左 Win"), ("cmd_r", 0x5C, "右 Win"),
        ("caps_lock", 0x14, "CapsLock"), ("num_lock", 0x90, "NumLock"), ("scroll_lock", 0x91, "ScrollLock"),
        ("space", 0x20, "空格"), ("enter", 0x0D, "Enter"), ("tab", 0x09, "Tab"), ("backspace", 0x08, "Backspace"),
        ("esc", 0x1B, "Esc"), ("delete", 0x2E, "Delete"), ("insert", 0x2D, "Insert"),
        ("home", 0x24, "Home"), ("end", 0x23, "End"), ("page_up", 0x21, "PageUp"), ("page_down", 0x22, "PageDown"),
        ("up", 0x26, "↑"), ("down", 0x28, "↓"), ("left", 0x25, "←"), ("right", 0x27, "→"),
        ("print_screen", 0x2C, "PrintScreen"), ("pause", 0x13, "Pause"), ("menu", 0x5D, "菜单键"),
        ("media_play_pause", 0xB3, "播放/暂停"), ("media_next", 0xB0, "下一曲"), ("media_previous", 0xB1, "上一曲"),
        ("media_volume_mute", 0xAD, "静音"), ("media_volume_down", 0xAE, "音量-"), ("media_volume_up", 0xAF, "音量+"),
        ("numpad0", 0x60, "小键盘 0"), ("numpad1", 0x61, "小键盘 1"), ("numpad2", 0x62, "小键盘 2"), ("numpad3", 0x63, "小键盘 3"),
        ("numpad4", 0x64, "小键盘 4"), ("numpad5", 0x65, "小键盘 5"), ("numpad6", 0x66, "小键盘 6"), ("numpad7", 0x67, "小键盘 7"),
        ("numpad8", 0x68, "小键盘 8"), ("numpad9", 0x69, "小键盘 9"),
        ("numpad_multiply", 0x6A, "小键盘 *"), ("numpad_add", 0x6B, "小键盘 +"), ("numpad_separator", 0x6C, "小键盘分隔"),
        ("numpad_subtract", 0x6D, "小键盘 -"), ("numpad_decimal", 0x6E, "小键盘 ."), ("numpad_divide", 0x6F, "小键盘 /"),
    ];

    private static readonly (char Char, int Vk)[] Symbols =
    [
        (';', 0xBA), ('=', 0xBB), (',', 0xBC), ('-', 0xBD), ('.', 0xBE), ('/', 0xBF), ('`', 0xC0),
        ('[', 0xDB), ('\\', 0xDC), (']', 0xDD), ('\'', 0xDE),
    ];

    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["alt_r"] = "alt_gr", ["ralt"] = "alt_gr", ["capslock"] = "caps_lock", ["caps lock"] = "caps_lock",
        ["shift_l"] = "shift", ["cmd_l"] = "cmd", ["win"] = "cmd", ["win_l"] = "cmd", ["win_r"] = "cmd_r",
        ["control_l"] = "ctrl_l", ["control_r"] = "ctrl_r", ["escape"] = "esc", ["return"] = "enter", [" "] = "space",
        ["mouse4"] = "x1", ["mouse5"] = "x2", ["xbutton1"] = "x1", ["xbutton2"] = "x2",
    };

    public const int VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12;

    public static bool IsModifierVk(int vk) => vk is 0x10 or 0x11 or 0x12 or >= 0xA0 and <= 0xA5 or 0x5B or 0x5C;

    public static ModifierKeys ModifierOf(int vk) => vk switch
    {
        0x10 or 0xA0 or 0xA1 => ModifierKeys.Shift,
        0x11 or 0xA2 or 0xA3 => ModifierKeys.Ctrl,
        0x12 or 0xA4 or 0xA5 => ModifierKeys.Alt,
        0x5B or 0x5C => ModifierKeys.Win,
        _ => ModifierKeys.None,
    };

    /// <summary>Canonical name for a configured key name, or null if unknown.</summary>
    public static string? Normalize(string name)
    {
        name = name.Trim().ToLowerInvariant();
        if (Aliases.TryGetValue(name, out var alias))
            name = alias;
        if (name is "x1" or "x2")
            return name;
        if (Special.Any(s => s.Name == name))
            return name;
        if (name.Length >= 2 && name[0] == 'f' && int.TryParse(name[1..], out var f) && f is >= 1 and <= 24)
            return name;
        if (name.Length == 1 && (char.IsAsciiLetterLower(name[0]) || char.IsAsciiDigit(name[0]) || Symbols.Any(s => s.Char == name[0])))
            return name;
        if (name.StartsWith("vk_", StringComparison.Ordinal) && int.TryParse(name[3..], out var vk) && vk is > 0 and < 256)
            return name;
        return null;
    }

    /// <summary>The name the keyboard hook reports for a virtual-key code.</summary>
    public static string FromVk(int vk)
    {
        foreach (var s in Special)
        {
            if (s.Vk == vk)
                return s.Name;
        }
        if (vk is >= 0x70 and <= 0x87)
            return "f" + (vk - 0x6F);
        if (vk is >= 0x41 and <= 0x5A)
            return ((char)(vk + 32)).ToString();
        if (vk is >= 0x30 and <= 0x39)
            return ((char)vk).ToString();
        foreach (var (c, v) in Symbols)
        {
            if (v == vk)
                return c.ToString();
        }
        return vk switch
        {
            0x10 => "shift",
            0x11 => "ctrl_l",
            0x12 => "alt_l",
            _ => $"vk_{vk}",
        };
    }

    /// <summary>Virtual-key code for a canonical key name (0 for mouse buttons or unknown names).</summary>
    public static int ToVk(string name)
    {
        foreach (var s in Special)
        {
            if (s.Name == name)
                return s.Vk;
        }
        if (name.Length >= 2 && name[0] == 'f' && int.TryParse(name[1..], out var f) && f is >= 1 and <= 24)
            return 0x6F + f;
        if (name.Length == 1)
        {
            char c = name[0];
            if (char.IsAsciiLetterLower(c))
                return c - 32;
            if (char.IsAsciiDigit(c))
                return c;
            foreach (var (sc, v) in Symbols)
            {
                if (sc == c)
                    return v;
            }
        }
        if (name.StartsWith("vk_", StringComparison.Ordinal) && int.TryParse(name[3..], out var vk))
            return vk;
        return 0;
    }

    public static string Display(string name)
    {
        if (name == "x1")
            return "鼠标侧键（后退）";
        if (name == "x2")
            return "鼠标侧键（前进）";
        foreach (var s in Special)
        {
            if (s.Name == name)
                return s.Display;
        }
        if (name.Length >= 2 && name[0] == 'f' && int.TryParse(name[1..], out _))
            return name.ToUpperInvariant();
        if (name.Length == 1)
            return name.ToUpperInvariant();
        return name;
    }

    /// <summary>Keys whose VK alone does not identify them, so SendInput needs KEYEVENTF_EXTENDEDKEY.</summary>
    public static bool IsExtendedVk(int vk) => vk is 0xA3 or 0xA5 or 0x5B or 0x5C or 0x5D
        or >= 0x21 and <= 0x28 or 0x2D or 0x2E or 0x6F or 0x90 or 0x2C;
}
