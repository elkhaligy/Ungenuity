using Ungenuity.Core.Models.Shortcuts;

namespace Ungenuity.Audio.Linux.Input;

internal static class XdgShortcutTriggerFormatter
{
    public static string GetPortalShortcutId(ShortcutAction action) => action switch
    {
        ShortcutAction.ToggleMicMute => "toggle_mic_mute",
        ShortcutAction.PushToMuteMic => "push_to_mute_mic",
        ShortcutAction.ToggleSidetone => "toggle_sidetone",
        ShortcutAction.ToggleEqBypass => "toggle_eq_bypass",
        ShortcutAction.ToggleRnNoise => "toggle_rnnoise",
        ShortcutAction.ToggleSpatialAudio => "toggle_spatial_audio",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unsupported shortcut action."),
    };

    public static bool TryParsePortalShortcutId(string? shortcutId, out ShortcutAction action)
    {
        switch (shortcutId)
        {
            case "toggle_mic_mute":
                action = ShortcutAction.ToggleMicMute;
                return true;
            case "push_to_mute_mic":
                action = ShortcutAction.PushToMuteMic;
                return true;
            case "toggle_sidetone":
                action = ShortcutAction.ToggleSidetone;
                return true;
            case "toggle_eq_bypass":
                action = ShortcutAction.ToggleEqBypass;
                return true;
            case "toggle_rnnoise":
                action = ShortcutAction.ToggleRnNoise;
                return true;
            case "toggle_spatial_audio":
                action = ShortcutAction.ToggleSpatialAudio;
                return true;
            default:
                action = default;
                return false;
        }
    }

    public static string GetPortalDescription(ShortcutAction action) => action switch
    {
        ShortcutAction.ToggleMicMute => "Toggle Mic Mute",
        ShortcutAction.PushToMuteMic => "Push-to-Mute Mic",
        ShortcutAction.ToggleSidetone => "Toggle Sidetone",
        ShortcutAction.ToggleEqBypass => "Toggle Playback EQ Bypass",
        ShortcutAction.ToggleRnNoise => "Toggle Mic RNNoise",
        ShortcutAction.ToggleSpatialAudio => "Toggle Spatial Audio",
        _ => action.ToString(),
    };

    /// <summary>
    /// Converts a keyboard <see cref="ShortcutTrigger"/> to the XDG GlobalShortcuts
    /// <c>preferred_trigger</c> format (e.g. <c>CTRL+ALT+m</c>, <c>LOGO+F9</c>).
    /// Returns <see langword="null"/> for mouse buttons or invalid triggers.
    /// </summary>
    public static string? FormatPreferredTrigger(ShortcutTrigger? trigger)
    {
        if (trigger is null || !trigger.IsValid || trigger.InputKind != ShortcutInputKind.Keyboard)
        {
            return null;
        }

        string? keySym = MapKeyToXkbKeySym(trigger.Key);
        if (keySym is null)
        {
            return null;
        }

        var parts = new List<string>(capacity: 3);
        if (trigger.Modifiers.HasFlag(ShortcutModifiers.Ctrl))
        {
            parts.Add("CTRL");
        }

        if (trigger.Modifiers.HasFlag(ShortcutModifiers.Alt))
        {
            parts.Add("ALT");
        }

        if (trigger.Modifiers.HasFlag(ShortcutModifiers.Shift))
        {
            parts.Add("SHIFT");
        }

        if (trigger.Modifiers.HasFlag(ShortcutModifiers.Win))
        {
            parts.Add("LOGO");
        }

        parts.Add(keySym);
        return string.Join('+', parts);
    }

    private static string? MapKeyToXkbKeySym(ShortcutKey key) => key switch
    {
        ShortcutKey.Backspace => "BackSpace",
        ShortcutKey.Tab => "Tab",
        ShortcutKey.Enter => "Return",
        ShortcutKey.Pause => "Pause",
        ShortcutKey.Space => "space",
        ShortcutKey.PageUp => "Page_Up",
        ShortcutKey.PageDown => "Page_Down",
        ShortcutKey.End => "End",
        ShortcutKey.Home => "Home",
        ShortcutKey.Left => "Left",
        ShortcutKey.Up => "Up",
        ShortcutKey.Right => "Right",
        ShortcutKey.Down => "Down",
        ShortcutKey.PrintScreen => "Print",
        ShortcutKey.Insert => "Insert",
        ShortcutKey.Delete => "Delete",
        ShortcutKey.ScrollLock => "Scroll_Lock",

        ShortcutKey.D0 => "0",
        ShortcutKey.D1 => "1",
        ShortcutKey.D2 => "2",
        ShortcutKey.D3 => "3",
        ShortcutKey.D4 => "4",
        ShortcutKey.D5 => "5",
        ShortcutKey.D6 => "6",
        ShortcutKey.D7 => "7",
        ShortcutKey.D8 => "8",
        ShortcutKey.D9 => "9",

        ShortcutKey.A => "a",
        ShortcutKey.B => "b",
        ShortcutKey.C => "c",
        ShortcutKey.D => "d",
        ShortcutKey.E => "e",
        ShortcutKey.F => "f",
        ShortcutKey.G => "g",
        ShortcutKey.H => "h",
        ShortcutKey.I => "i",
        ShortcutKey.J => "j",
        ShortcutKey.K => "k",
        ShortcutKey.L => "l",
        ShortcutKey.M => "m",
        ShortcutKey.N => "n",
        ShortcutKey.O => "o",
        ShortcutKey.P => "p",
        ShortcutKey.Q => "q",
        ShortcutKey.R => "r",
        ShortcutKey.S => "s",
        ShortcutKey.T => "t",
        ShortcutKey.U => "u",
        ShortcutKey.V => "v",
        ShortcutKey.W => "w",
        ShortcutKey.X => "x",
        ShortcutKey.Y => "y",
        ShortcutKey.Z => "z",

        ShortcutKey.NumPad0 => "KP_0",
        ShortcutKey.NumPad1 => "KP_1",
        ShortcutKey.NumPad2 => "KP_2",
        ShortcutKey.NumPad3 => "KP_3",
        ShortcutKey.NumPad4 => "KP_4",
        ShortcutKey.NumPad5 => "KP_5",
        ShortcutKey.NumPad6 => "KP_6",
        ShortcutKey.NumPad7 => "KP_7",
        ShortcutKey.NumPad8 => "KP_8",
        ShortcutKey.NumPad9 => "KP_9",
        ShortcutKey.NumPadMultiply => "KP_Multiply",
        ShortcutKey.NumPadAdd => "KP_Add",
        ShortcutKey.NumPadSubtract => "KP_Subtract",
        ShortcutKey.NumPadDecimal => "KP_Decimal",
        ShortcutKey.NumPadDivide => "KP_Divide",

        ShortcutKey.F1 => "F1",
        ShortcutKey.F2 => "F2",
        ShortcutKey.F3 => "F3",
        ShortcutKey.F4 => "F4",
        ShortcutKey.F5 => "F5",
        ShortcutKey.F6 => "F6",
        ShortcutKey.F7 => "F7",
        ShortcutKey.F8 => "F8",
        ShortcutKey.F9 => "F9",
        ShortcutKey.F10 => "F10",
        ShortcutKey.F11 => "F11",
        ShortcutKey.F12 => "F12",
        ShortcutKey.F13 => "F13",
        ShortcutKey.F14 => "F14",
        ShortcutKey.F15 => "F15",
        ShortcutKey.F16 => "F16",
        ShortcutKey.F17 => "F17",
        ShortcutKey.F18 => "F18",
        ShortcutKey.F19 => "F19",
        ShortcutKey.F20 => "F20",
        ShortcutKey.F21 => "F21",
        ShortcutKey.F22 => "F22",
        ShortcutKey.F23 => "F23",
        ShortcutKey.F24 => "F24",

        ShortcutKey.OemSemicolon => "semicolon",
        ShortcutKey.OemPlus => "equal",
        ShortcutKey.OemComma => "comma",
        ShortcutKey.OemMinus => "minus",
        ShortcutKey.OemPeriod => "period",
        ShortcutKey.OemQuestion => "slash",
        ShortcutKey.OemTilde => "grave",
        ShortcutKey.OemOpenBrackets => "bracketleft",
        ShortcutKey.OemPipe => "backslash",
        ShortcutKey.OemCloseBrackets => "bracketright",
        ShortcutKey.OemQuotes => "apostrophe",

        _ => null,
    };
}
