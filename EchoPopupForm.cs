using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace EchoApp;

/// <summary>
/// Echo'nun ekranda açtığı modern, karanlık cam görünümlü yerel pop-up penceresi.
/// Arka plan akışını bloklamaz (Show ile açılır).
/// </summary>
public sealed class EchoPopupForm : Form
{
    public static void ShowPopup(Control invoker, string title, string message, int autoCloseSeconds = 0)
    {
        void ShowOnUi()
        {
            var popup = new EchoPopupForm(title, message, autoCloseSeconds);
            popup.Show();
        }

        if (invoker.IsDisposed) return;
        if (invoker.InvokeRequired) invoker.BeginInvoke(ShowOnUi);
        else ShowOnUi();
    }

    private EchoPopupForm(string title, string message, int autoCloseSeconds)
    {
        Text = string.IsNullOrWhiteSpace(title) ? "Echo Bildirimi" : title.Trim();
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ShowInTaskbar = true;
        BackColor = Color.FromArgb(10, 15, 28);
        ForeColor = Color.FromArgb(241, 245, 249);
        Size = new Size(420, 210);
        Padding = new Padding(20);
        DoubleBuffered = true;

        var lblTitle = new Label
        {
            Text = "●  " + Text.ToUpperInvariant(),
            Font = new Font("Segoe UI", 10f, FontStyle.Bold),
            ForeColor = Color.FromArgb(56, 189, 248),
            AutoSize = false,
            Dock = DockStyle.Top,
            Height = 28
        };

        var lblBody = new Label
        {
            Text = string.IsNullOrWhiteSpace(message) ? "Merhaba!" : message.Trim(),
            Font = new Font("Segoe UI", 12f, FontStyle.Regular),
            ForeColor = Color.FromArgb(226, 232, 240),
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };

        var bottomPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 40
        };

        var btnOk = new Button
        {
            Text = "Tamam",
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(22, 78, 99),
            ForeColor = Color.FromArgb(224, 242, 254),
            Size = new Size(96, 32),
            Anchor = AnchorStyles.Right | AnchorStyles.Bottom,
            Location = new Point(bottomPanel.Width - 96, 4),
            Cursor = Cursors.Hand
        };
        btnOk.FlatAppearance.BorderColor = Color.FromArgb(56, 189, 248);
        btnOk.FlatAppearance.BorderSize = 1;
        btnOk.Click += (_, _) => Close();
        bottomPanel.Controls.Add(btnOk);

        Controls.Add(lblBody);
        Controls.Add(bottomPanel);
        Controls.Add(lblTitle);

        Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(Color.FromArgb(140, 56, 189, 248), 2f);
            e.Graphics.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);
        };

        // Pencereyi sürükleyebilme
        MouseDown += DragStart;
        lblTitle.MouseDown += DragStart;
        lblBody.MouseDown += DragStart;

        if (autoCloseSeconds > 0)
        {
            var t = new System.Windows.Forms.Timer { Interval = Math.Clamp(autoCloseSeconds, 2, 120) * 1000 };
            t.Tick += (_, _) => { t.Stop(); t.Dispose(); if (!IsDisposed) Close(); };
            t.Start();
        }
    }

    private Point _dragOffset;
    private void DragStart(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        _dragOffset = e.Location;
        if (sender is Control c && c != this)
            _dragOffset = new Point(e.X + c.Left, e.Y + c.Top);
        MouseMove -= DragMove;
        MouseUp -= DragEnd;
        MouseMove += DragMove;
        MouseUp += DragEnd;
    }

    private void DragMove(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
            Location = new Point(Cursor.Position.X - _dragOffset.X, Cursor.Position.Y - _dragOffset.Y);
    }

    private void DragEnd(object? sender, MouseEventArgs e)
    {
        MouseMove -= DragMove;
        MouseUp -= DragEnd;
    }
}
