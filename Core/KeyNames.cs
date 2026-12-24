namespace KeyStep.Core;

/// <summary>把 Windows 虚拟键码映射成可读名称。</summary>
public static class KeyNames
{
    public static string Friendly(int vk)
    {
        // 字母与数字
        if (vk is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A)
            return ((char)vk).ToString();

        // 小键盘数字
        if (vk is >= 0x60 and <= 0x69)
            return "Num" + (vk - 0x60);

        // F1~F24
        if (vk is >= 0x70 and <= 0x87)
            return "F" + (vk - 0x6F);

        return vk switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0C => "Clear",
            0x0D => "Enter",
            0x10 => "Shift",
            0x11 => "Ctrl",
            0x12 => "Alt",
            0x13 => "Pause",
            0x14 => "CapsLock",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "←",
            0x26 => "↑",
            0x27 => "→",
            0x28 => "↓",
            0x2D => "Insert",
            0x2E => "Delete",
            0x5B => "L-Win",
            0x5C => "R-Win",
            0xA0 => "L-Shift",
            0xA1 => "R-Shift",
            0xA2 => "L-Ctrl",
            0xA3 => "R-Ctrl",
            0xA4 => "L-Alt",
            0xA5 => "R-Alt",
            0xBA => ";",
            0xBB => "=",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            0xC0 => "`",
            0xDB => "[",
            0xDC => "\\",
            0xDD => "]",
            0xDE => "'",
            0x6A => "Num*",
            0x6B => "Num+",
            0x6D => "Num-",
            0x6E => "Num.",
            0x6F => "Num/",
            0x90 => "NumLock",
            0x91 => "ScrollLock",
            _ => "VK" + vk
        };
    }
}
