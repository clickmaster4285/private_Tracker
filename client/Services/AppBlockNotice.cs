using System.Text.Json;
using client.Core;

namespace client.Services;

/// <summary>
/// Shows one dialog when the service kills a process because AppLocker is not enforcing.
/// While AppLocker verify is good, the service records nothing and this stays quiet
/// so Windows' own "blocked by your organization" dialog is the only prompt.
/// </summary>
public static class AppBlockNotice
{
    private static int _started;

    public static void Start()
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;

        var thread = new Thread(Loop);
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Name = "app-block-notice";
        thread.Start();
    }

    private static void Loop()
    {
#if FACE_WINFORMS_LOCKER
        string? seen = null;
        var marker = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppInfo.DataFolderName,
            "last-app-block.txt");
        while (true)
        {
            Thread.Sleep(1000);
            try
            {
                var notice = Poll();
                if (notice is null || notice.Value.Id == seen)
                    continue;
                if (AlreadyShown(marker, notice.Value.Id))
                {
                    seen = notice.Value.Id;
                    continue;
                }
                using var mutex = new Mutex(false, "Local\\AlphaAITracker.AppBlockNotice");
                var owned = false;
                try
                {
                    owned = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    owned = true;
                }
                if (!owned)
                    continue;
                try
                {
                    if (AlreadyShown(marker, notice.Value.Id))
                    {
                        seen = notice.Value.Id;
                        continue;
                    }
                    MarkShown(marker, notice.Value.Id);
                    seen = notice.Value.Id;
                    using var dialog = new BlockDialog(
                        FriendlyName(notice.Value.Name, notice.Value.Path),
                        FileLabel(notice.Value.Name, notice.Value.Path));
                    dialog.ShowDialog();
                }
                finally
                {
                    try { mutex.ReleaseMutex(); } catch { /* ignore */ }
                }
            }
            catch
            {
                /* keep polling */
            }
        }
#else
        return;
#endif
    }

#if FACE_WINFORMS_LOCKER
    private readonly record struct Notice(string Id, string Name, string Path);

    private static Notice? Poll()
    {
        var (connected, body) = DlpPipeClient.SendAsync(
            new { op = "GetEnforceStatus" },
            connectTimeoutMs: 1500,
            responseTimeoutMs: 3000).GetAwaiter().GetResult();
        if (!connected || string.IsNullOrWhiteSpace(body))
            return null;
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("lastAppBlock", out var block) ||
            block.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        var id = block.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        var name = block.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
        var path = block.TryGetProperty("path", out var pathEl) ? pathEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(id))
            return null;
        return new Notice(id, string.IsNullOrWhiteSpace(name) ? "" : name!, path ?? "");
    }

    private static bool AlreadyShown(string path, string id)
    {
        try
        {
            return File.Exists(path) &&
                   string.Equals(File.ReadAllText(path).Trim(), id, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void MarkShown(string path, string id)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, id);
        }
        catch
        {
            /* the in-memory id still suppresses repeats in this process */
        }
    }

    /// <summary>
    /// The name people know ("Microsoft Edge WebView2", "Notepad") from the program's own
    /// version information, not the process name ("msedgewebview2").
    /// </summary>
    private static string FriendlyName(string processName, string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
                foreach (var candidate in new[] { vi.FileDescription, vi.ProductName })
                {
                    var c = candidate?.Trim();
                    if (!string.IsNullOrEmpty(c) && c.Length <= 80)
                        return c;
                }
            }
        }
        catch
        {
            /* fall back to the process name */
        }
        if (!string.IsNullOrWhiteSpace(processName))
            return processName;
        return string.IsNullOrWhiteSpace(path) ? "This application" : System.IO.Path.GetFileNameWithoutExtension(path);
    }

    private static string FileLabel(string processName, string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            return System.IO.Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(processName) ? "" : processName + ".exe";
    }

    /// <summary>Calm, professional notice in the Windows style: what happened, what to do.</summary>
    private sealed class BlockDialog : System.Windows.Forms.Form
    {
        private static readonly System.Drawing.Color Navy = System.Drawing.Color.FromArgb(11, 37, 69);
        private static readonly System.Drawing.Color Ink = System.Drawing.Color.FromArgb(17, 24, 39);
        private static readonly System.Drawing.Color Muted = System.Drawing.Color.FromArgb(75, 85, 99);
        private static readonly System.Drawing.Color Faint = System.Drawing.Color.FromArgb(107, 114, 128);
        private static readonly System.Drawing.Color Footer = System.Drawing.Color.FromArgb(243, 244, 246);

        public BlockDialog(string appName, string fileLabel)
        {
            Text = "Application blocked";
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
            TopMost = true;
            AutoScaleMode = System.Windows.Forms.AutoScaleMode.Dpi;
            ClientSize = new System.Drawing.Size(520, 268);
            BackColor = System.Drawing.Color.White;
            Font = new System.Drawing.Font("Segoe UI", 10f);
            try { Icon = System.Drawing.SystemIcons.Shield; } catch { /* default icon */ }

            // Header band
            var header = new System.Windows.Forms.Panel
            {
                Dock = System.Windows.Forms.DockStyle.Top,
                Height = 64,
                BackColor = Navy,
            };
            var shield = new System.Windows.Forms.PictureBox
            {
                Location = new System.Drawing.Point(22, 16),
                Size = new System.Drawing.Size(32, 32),
                SizeMode = System.Windows.Forms.PictureBoxSizeMode.Zoom,
                BackColor = System.Drawing.Color.Transparent,
            };
            try { shield.Image = new System.Drawing.Icon(System.Drawing.SystemIcons.Shield, 32, 32).ToBitmap(); } catch { /* no icon */ }
            var headerText = new System.Windows.Forms.Label
            {
                Text = "Application blocked",
                Font = new System.Drawing.Font("Segoe UI Semibold", 14f),
                ForeColor = System.Drawing.Color.White,
                BackColor = System.Drawing.Color.Transparent,
                AutoSize = false,
                Location = new System.Drawing.Point(66, 0),
                Size = new System.Drawing.Size(440, 64),
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
            };
            header.Controls.Add(shield);
            header.Controls.Add(headerText);

            var title = new System.Windows.Forms.Label
            {
                Text = appName,
                Font = new System.Drawing.Font("Segoe UI Semibold", 12.5f),
                ForeColor = Ink,
                AutoSize = false,
                AutoEllipsis = true,
                Location = new System.Drawing.Point(24, 80),
                Size = new System.Drawing.Size(472, 28),
            };
            var body = new System.Windows.Forms.Label
            {
                Text = "This application is not approved for use on this computer, so it has been closed.\r\n\r\n" +
                       "If you need it for your work, please contact your IT administrator.",
                ForeColor = Muted,
                AutoSize = false,
                Location = new System.Drawing.Point(24, 110),
                Size = new System.Drawing.Size(472, 72),
            };
            var file = new System.Windows.Forms.Label
            {
                Text = string.IsNullOrWhiteSpace(fileLabel) ? "" : "File: " + fileLabel,
                Font = new System.Drawing.Font("Segoe UI", 8.5f),
                ForeColor = Faint,
                AutoSize = false,
                AutoEllipsis = true,
                Location = new System.Drawing.Point(24, 184),
                Size = new System.Drawing.Size(472, 18),
            };

            // Footer bar with the button, like a Windows dialog
            var footer = new System.Windows.Forms.Panel
            {
                Dock = System.Windows.Forms.DockStyle.Bottom,
                Height = 56,
                BackColor = Footer,
            };
            var managed = new System.Windows.Forms.Label
            {
                Text = "This computer is managed by your organization.",
                Font = new System.Drawing.Font("Segoe UI", 8.5f),
                ForeColor = Faint,
                AutoSize = false,
                Location = new System.Drawing.Point(24, 0),
                Size = new System.Drawing.Size(340, 56),
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
            };
            var ok = new System.Windows.Forms.Button
            {
                Text = "OK",
                DialogResult = System.Windows.Forms.DialogResult.OK,
                Location = new System.Drawing.Point(404, 12),
                Size = new System.Drawing.Size(92, 32),
                FlatStyle = System.Windows.Forms.FlatStyle.System,
            };
            footer.Controls.Add(managed);
            footer.Controls.Add(ok);

            AcceptButton = ok;
            CancelButton = ok;
            Controls.Add(title);
            Controls.Add(body);
            Controls.Add(file);
            Controls.Add(footer);
            Controls.Add(header);
        }
    }
#endif
}
