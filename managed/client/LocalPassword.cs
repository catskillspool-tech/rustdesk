using System;
using System.Drawing;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace DesktopRemote.Management
{
    // This dialog has no portal, configuration, clipboard or logging access.
    internal static class LocalPassword
    {
        internal const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        internal static string Generate()
        {
            var bytes = new byte[32];
            var result = new char[24];
            try
            {
                int next = 0;
                int limit = 256 - (256 % Alphabet.Length);
                using (var rng = RandomNumberGenerator.Create())
                {
                    while (next < result.Length)
                    {
                        rng.GetBytes(bytes);
                        foreach (var sample in bytes)
                        {
                            if (sample >= limit) continue;
                            result[next++] = Alphabet[sample % Alphabet.Length];
                            if (next == result.Length) break;
                        }
                    }
                }
                return new string(result);
            }
            finally
            {
                Array.Clear(bytes, 0, bytes.Length);
                Array.Clear(result, 0, result.Length);
            }
        }

        internal static void Show(Form parent)
        {
            using (var dialog = new Form { Text = "Desktop Custom R3 - Local password", StartPosition = FormStartPosition.CenterParent,
                    ClientSize = new Size(480, 215), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false })
            using (var expiry = new Timer { Interval = 120000 })
            {
                var note = new Label { Left = 20, Top = 18, Width = 440, Height = 72,
                    Text = "Optional password suggestion for this PC. Save it in your password manager and set it yourself in Desktop > Settings > Security if needed. This window closes in two minutes. Connection approval stays on." };
                var field = new TextBox { Left = 20, Top = 96, Width = 440, ReadOnly = true, ShortcutsEnabled = false,
                    UseSystemPasswordChar = true, Text = Generate(), Font = new Font(FontFamily.GenericMonospace, 13) };
                var show = new CheckBox { Left = 20, Top = 150, AutoSize = true, Text = "Show password" };
                var close = new Button { Left = 345, Top = 145, Width = 115, Height = 32, Text = "Close", DialogResult = DialogResult.OK };
                show.CheckedChanged += (s, e) => field.UseSystemPasswordChar = !show.Checked;
                dialog.Deactivate += (s, e) => show.Checked = false;
                expiry.Tick += (s, e) => dialog.Close();
                dialog.Controls.AddRange(new Control[] { note, field, show, close });
                dialog.CancelButton = close;
                expiry.Start();
                try { dialog.ShowDialog(parent); } finally { expiry.Stop(); field.Clear(); }
            }
        }
    }
}
