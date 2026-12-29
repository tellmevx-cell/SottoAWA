using System;
using System.Collections.Generic;
using AwAUI.Platform;

namespace SottoAwA.Core;

/// <summary>
/// Zero-reflection NativeAOT-safe parser and formatter for global hotkey strings
/// (e.g., "Ctrl+Alt+S", "Alt+Shift+Q", "Ctrl+F2").
/// </summary>
public static class HotKeyParser
{
    public const string DefaultBubble = "Ctrl+Alt+A";
    public const string DefaultScreenshot = "Ctrl+Alt+S";
    public const string DefaultSelection = "Ctrl+Alt+D";

    public static bool IsModifierOnly(PhysicalKey key) => key is
        PhysicalKey.ControlLeft or PhysicalKey.ControlRight or
        PhysicalKey.AltLeft or PhysicalKey.AltRight or
        PhysicalKey.ShiftLeft or PhysicalKey.ShiftRight or
        PhysicalKey.MetaLeft or PhysicalKey.MetaRight or
        PhysicalKey.Unknown;

    public static bool TryFormatFromKeyEvent(PhysicalKey key, KeyModifiers mods, out string formatted)
    {
        formatted = string.Empty;
        if (IsModifierOnly(key)) return false;

        string? keyName = KeyToName(key);
        if (keyName is null) return false;

        // Require at least one modifier for non-function keys to prevent hijacking normal typing
        bool isFunctionKey = key is >= PhysicalKey.F1 and <= PhysicalKey.F12 or PhysicalKey.PrintScreen;
        KeyModifiers cleanMods = mods & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift | KeyModifiers.Meta);
        if (!isFunctionKey && cleanMods == KeyModifiers.None)
            return false;

        var parts = new List<string>(5);
        if (cleanMods.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (cleanMods.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (cleanMods.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (cleanMods.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        parts.Add(keyName);

        formatted = string.Join("+", parts);
        return true;
    }

    public static bool TryParse(string? text, out GlobalHotKeyGesture gesture, out string normalized)
    {
        gesture = default;
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return false;

        KeyModifiers mods = KeyModifiers.None;
        PhysicalKey key = PhysicalKey.Unknown;

        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    mods |= KeyModifiers.Control;
                    break;
                case "alt":
                case "option":
                    mods |= KeyModifiers.Alt;
                    break;
                case "shift":
                    mods |= KeyModifiers.Shift;
                    break;
                case "win":
                case "meta":
                case "super":
                    mods |= KeyModifiers.Meta;
                    break;
                default:
                    if (key != PhysicalKey.Unknown) return false;
                    key = NameToKey(raw);
                    if (key == PhysicalKey.Unknown) return false;
                    break;
            }
        }

        if (key == PhysicalKey.Unknown) return false;
        if (!TryFormatFromKeyEvent(key, mods, out normalized)) return false;

        gesture = new GlobalHotKeyGesture(key, mods);
        return true;
    }

    private static string? KeyToName(PhysicalKey key) => key switch
    {
        >= PhysicalKey.KeyA and <= PhysicalKey.KeyZ => ((char)('A' + (key - PhysicalKey.KeyA))).ToString(),
        >= PhysicalKey.Digit0 and <= PhysicalKey.Digit9 => ((char)('0' + (key - PhysicalKey.Digit0))).ToString(),
        >= PhysicalKey.F1 and <= PhysicalKey.F12 => "F" + (1 + (key - PhysicalKey.F1)),
        PhysicalKey.Space => "Space",
        PhysicalKey.Tab => "Tab",
        PhysicalKey.Backquote => "`",
        PhysicalKey.Minus => "-",
        PhysicalKey.Equal => "=",
        PhysicalKey.BracketLeft => "[",
        PhysicalKey.BracketRight => "]",
        PhysicalKey.Semicolon => ";",
        PhysicalKey.Quote => "'",
        PhysicalKey.Comma => ",",
        PhysicalKey.Period => ".",
        PhysicalKey.Slash => "/",
        PhysicalKey.Backslash => "\\",
        PhysicalKey.Insert => "Insert",
        PhysicalKey.Delete => "Delete",
        PhysicalKey.Home => "Home",
        PhysicalKey.End => "End",
        PhysicalKey.PageUp => "PageUp",
        PhysicalKey.PageDown => "PageDown",
        PhysicalKey.PrintScreen => "PrintScreen",
        _ => null,
    };

    private static PhysicalKey NameToKey(string token)
    {
        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            if (c is >= 'A' and <= 'Z') return (PhysicalKey)((int)PhysicalKey.KeyA + (c - 'A'));
            if (c is >= '0' and <= '9') return (PhysicalKey)((int)PhysicalKey.Digit0 + (c - '0'));
            return c switch
            {
                '`' => PhysicalKey.Backquote,
                '-' => PhysicalKey.Minus,
                '=' => PhysicalKey.Equal,
                '[' => PhysicalKey.BracketLeft,
                ']' => PhysicalKey.BracketRight,
                ';' => PhysicalKey.Semicolon,
                '\'' => PhysicalKey.Quote,
                ',' => PhysicalKey.Comma,
                '.' => PhysicalKey.Period,
                '/' => PhysicalKey.Slash,
                '\\' => PhysicalKey.Backslash,
                _ => PhysicalKey.Unknown,
            };
        }

        return token.ToUpperInvariant() switch
        {
            "F1" => PhysicalKey.F1,
            "F2" => PhysicalKey.F2,
            "F3" => PhysicalKey.F3,
            "F4" => PhysicalKey.F4,
            "F5" => PhysicalKey.F5,
            "F6" => PhysicalKey.F6,
            "F7" => PhysicalKey.F7,
            "F8" => PhysicalKey.F8,
            "F9" => PhysicalKey.F9,
            "F10" => PhysicalKey.F10,
            "F11" => PhysicalKey.F11,
            "F12" => PhysicalKey.F12,
            "SPACE" => PhysicalKey.Space,
            "TAB" => PhysicalKey.Tab,
            "INSERT" => PhysicalKey.Insert,
            "DELETE" => PhysicalKey.Delete,
            "HOME" => PhysicalKey.Home,
            "END" => PhysicalKey.End,
            "PAGEUP" => PhysicalKey.PageUp,
            "PAGEDOWN" => PhysicalKey.PageDown,
            "PRINTSCREEN" => PhysicalKey.PrintScreen,
            _ => PhysicalKey.Unknown,
        };
    }
}
