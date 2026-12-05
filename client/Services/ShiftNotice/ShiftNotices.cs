namespace client.Services.ShiftNotice;

/// <summary>
/// Small non-blocking shift cards on the employee's desktop (bottom-right, topmost, never take
/// focus): "Your shift ends in 5 minutes", "+10 minutes extra time given …", the sign-out
/// countdown. Platform-neutral facade: a no-op (countdown = plain wait) outside the Windows
/// WinForms build. Never throws.
/// </summary>
public static class ShiftNotices
{
    /// <summary>Show one card that closes by itself after <paramref name="seconds"/>.</summary>
    public static void Show(string title, string message, int seconds = 12)
    {
#if FACE_WINFORMS_LOCKER
        if (!OperatingSystem.IsWindows()) return;
        try { ShiftNoticeCardHost.Show(title, message, Math.Clamp(seconds, 2, 120)); }
        catch { /* a card is never worth a crash */ }
#endif
    }

    /// <summary>
    /// Card whose text counts down once a second (<paramref name="message"/> gets the seconds
    /// left: N, N-1 … 1). Returns after <paramref name="seconds"/>, or early when
    /// <paramref name="ct"/> is cancelled (the card closes either way; no exception).
    /// </summary>
    public static async Task CountdownAsync(string title, Func<int, string> message, int seconds, CancellationToken ct)
    {
        seconds = Math.Clamp(seconds, 1, 120);
#if FACE_WINFORMS_LOCKER
        object? card = null;
        if (OperatingSystem.IsWindows())
        {
            try { card = ShiftNoticeCardHost.Show(title, SafeText(message, seconds), seconds + 3); }
            catch { card = null; }
        }
#endif
        try
        {
            for (var left = seconds; left >= 1; left--)
            {
#if FACE_WINFORMS_LOCKER
                if (card != null && left != seconds)
                {
                    try { ShiftNoticeCardHost.Update(card, SafeText(message, left)); }
                    catch { /* ignore */ }
                }
#endif
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* cancelled: just close the card */ }
        finally
        {
#if FACE_WINFORMS_LOCKER
            if (card != null)
            {
                try { ShiftNoticeCardHost.Close(card); }
                catch { /* ignore */ }
            }
#endif
        }
    }

    private static string SafeText(Func<int, string> message, int left)
    {
        try { return message(left) ?? ""; }
        catch { return ""; }
    }
}
