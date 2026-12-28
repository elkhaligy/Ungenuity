using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Ungenuity.Core.Models.Shortcuts;

namespace Ungenuity.App.Avalonia.Services;

internal static class AvaloniaWindowTriggerCapture
{
    public static async Task<ShortcutTrigger?> CaptureNextKeyboardTriggerAsync(
        Func<TopLevel?> topLevelProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topLevelProvider);

        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        TopLevel? topLevel = await Dispatcher.UIThread.InvokeAsync(topLevelProvider);
        if (topLevel is null || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var tcs = new TaskCompletionSource<ShortcutTrigger?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                tcs.TrySetResult(null);
                return;
            }

            if (IsModifierOnlyKey(e.Key))
            {
                return;
            }

            ShortcutKey? mappedKey = MapAvaloniaKey(e.Key);
            if (!mappedKey.HasValue)
            {
                return;
            }

            ShortcutModifiers modifiers = MapModifiers(e.KeyModifiers);
            var candidate = new ShortcutTrigger(ShortcutInputKind.Keyboard, mappedKey.Value, modifiers);
            if (!candidate.IsValid)
            {
                return;
            }

            e.Handled = true;
            tcs.TrySetResult(candidate);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
            topLevel.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel));

        using CancellationTokenRegistration cancelReg = cancellationToken.Register(() => tcs.TrySetResult(null));

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                topLevel.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown));
        }
    }

    private static bool IsModifierOnlyKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin;

    private static ShortcutModifiers MapModifiers(KeyModifiers modifiers)
    {
        ShortcutModifiers result = ShortcutModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Control))
        {
            result |= ShortcutModifiers.Ctrl;
        }

        if (modifiers.HasFlag(KeyModifiers.Alt))
        {
            result |= ShortcutModifiers.Alt;
        }

        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            result |= ShortcutModifiers.Shift;
        }

        if (modifiers.HasFlag(KeyModifiers.Meta))
        {
            result |= ShortcutModifiers.Win;
        }

        return result;
    }

    private static ShortcutKey? MapAvaloniaKey(Key key) => key switch
    {
        Key.Back => ShortcutKey.Backspace,
        Key.Tab => ShortcutKey.Tab,
        Key.Enter => ShortcutKey.Enter,
        Key.Pause => ShortcutKey.Pause,
        Key.Space => ShortcutKey.Space,
        Key.PageUp => ShortcutKey.PageUp,
        Key.PageDown => ShortcutKey.PageDown,
        Key.End => ShortcutKey.End,
        Key.Home => ShortcutKey.Home,
        Key.Left => ShortcutKey.Left,
        Key.Up => ShortcutKey.Up,
        Key.Right => ShortcutKey.Right,
        Key.Down => ShortcutKey.Down,
        Key.PrintScreen => ShortcutKey.PrintScreen,
        Key.Insert => ShortcutKey.Insert,
        Key.Delete => ShortcutKey.Delete,

        Key.D0 => ShortcutKey.D0,
        Key.D1 => ShortcutKey.D1,
        Key.D2 => ShortcutKey.D2,
        Key.D3 => ShortcutKey.D3,
        Key.D4 => ShortcutKey.D4,
        Key.D5 => ShortcutKey.D5,
        Key.D6 => ShortcutKey.D6,
        Key.D7 => ShortcutKey.D7,
        Key.D8 => ShortcutKey.D8,
        Key.D9 => ShortcutKey.D9,

        Key.A => ShortcutKey.A,
        Key.B => ShortcutKey.B,
        Key.C => ShortcutKey.C,
        Key.D => ShortcutKey.D,
        Key.E => ShortcutKey.E,
        Key.F => ShortcutKey.F,
        Key.G => ShortcutKey.G,
        Key.H => ShortcutKey.H,
        Key.I => ShortcutKey.I,
        Key.J => ShortcutKey.J,
        Key.K => ShortcutKey.K,
        Key.L => ShortcutKey.L,
        Key.M => ShortcutKey.M,
        Key.N => ShortcutKey.N,
        Key.O => ShortcutKey.O,
        Key.P => ShortcutKey.P,
        Key.Q => ShortcutKey.Q,
        Key.R => ShortcutKey.R,
        Key.S => ShortcutKey.S,
        Key.T => ShortcutKey.T,
        Key.U => ShortcutKey.U,
        Key.V => ShortcutKey.V,
        Key.W => ShortcutKey.W,
        Key.X => ShortcutKey.X,
        Key.Y => ShortcutKey.Y,
        Key.Z => ShortcutKey.Z,

        Key.NumPad0 => ShortcutKey.NumPad0,
        Key.NumPad1 => ShortcutKey.NumPad1,
        Key.NumPad2 => ShortcutKey.NumPad2,
        Key.NumPad3 => ShortcutKey.NumPad3,
        Key.NumPad4 => ShortcutKey.NumPad4,
        Key.NumPad5 => ShortcutKey.NumPad5,
        Key.NumPad6 => ShortcutKey.NumPad6,
        Key.NumPad7 => ShortcutKey.NumPad7,
        Key.NumPad8 => ShortcutKey.NumPad8,
        Key.NumPad9 => ShortcutKey.NumPad9,
        Key.Multiply => ShortcutKey.NumPadMultiply,
        Key.Add => ShortcutKey.NumPadAdd,
        Key.Subtract => ShortcutKey.NumPadSubtract,
        Key.Decimal => ShortcutKey.NumPadDecimal,
        Key.Divide => ShortcutKey.NumPadDivide,

        Key.F1 => ShortcutKey.F1,
        Key.F2 => ShortcutKey.F2,
        Key.F3 => ShortcutKey.F3,
        Key.F4 => ShortcutKey.F4,
        Key.F5 => ShortcutKey.F5,
        Key.F6 => ShortcutKey.F6,
        Key.F7 => ShortcutKey.F7,
        Key.F8 => ShortcutKey.F8,
        Key.F9 => ShortcutKey.F9,
        Key.F10 => ShortcutKey.F10,
        Key.F11 => ShortcutKey.F11,
        Key.F12 => ShortcutKey.F12,
        Key.F13 => ShortcutKey.F13,
        Key.F14 => ShortcutKey.F14,
        Key.F15 => ShortcutKey.F15,
        Key.F16 => ShortcutKey.F16,
        Key.F17 => ShortcutKey.F17,
        Key.F18 => ShortcutKey.F18,
        Key.F19 => ShortcutKey.F19,
        Key.F20 => ShortcutKey.F20,
        Key.F21 => ShortcutKey.F21,
        Key.F22 => ShortcutKey.F22,
        Key.F23 => ShortcutKey.F23,
        Key.F24 => ShortcutKey.F24,

        Key.Scroll => ShortcutKey.ScrollLock,

        Key.OemSemicolon => ShortcutKey.OemSemicolon,
        Key.OemPlus => ShortcutKey.OemPlus,
        Key.OemComma => ShortcutKey.OemComma,
        Key.OemMinus => ShortcutKey.OemMinus,
        Key.OemPeriod => ShortcutKey.OemPeriod,
        Key.OemQuestion => ShortcutKey.OemQuestion,
        Key.OemTilde => ShortcutKey.OemTilde,
        Key.OemOpenBrackets => ShortcutKey.OemOpenBrackets,
        Key.OemPipe => ShortcutKey.OemPipe,
        Key.OemCloseBrackets => ShortcutKey.OemCloseBrackets,
        Key.OemQuotes => ShortcutKey.OemQuotes,

        _ => null,
    };
}
