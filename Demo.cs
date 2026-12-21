using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Linq;
using F = System.Windows.Forms;

// A local, single-purpose form lets the user try the actual background route without a network or account.
static class Demo
{
    public const string Script = "在「目的地」输入 上海\n点击 查询\n等待出现 已查询 上海";
    static readonly Color ink = Color.FromArgb(23, 30, 34), accent = Color.FromArgb(255, 106, 55), paper = Color.FromArgb(248, 248, 244);
    sealed class TravelForm : F.Form
    {
        protected override bool ShowWithoutActivation => true;
        internal bool complete;
        public TravelForm()
        {
            SetStyle(F.ControlStyles.OptimizedDoubleBuffer | F.ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaint(F.PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(DeviceDpi / 96f, DeviceDpi / 96f);
            using (var dark = new SolidBrush(ink))
            using (var highlight = new SolidBrush(accent))
            using (var pen = new Pen(ink, 3))
            {
                g.FillRectangle(dark, 0, 0, 610, 58);
                g.FillRectangle(highlight, 24, 18, 6, 22);
                g.FillRectangle(Brushes.White, 25, 205, 560, 125);
                int x = complete ? 533 : 294;
                g.DrawLine(pen, 60, 275, 536, 275);
                for (int i = 0; i <= 4; i++)
                {
                    int pos = 60 + i * 119;
                    g.FillEllipse(Brushes.White, pos - 5, 270, 10, 10);
                    g.DrawEllipse(pen, pos - 5, 270, 10, 10);
                }
                g.FillEllipse(highlight, x - 10, 265, 20, 20);
                g.DrawEllipse(pen, x - 10, 265, 20, 20);
            }
        }
    }
    public static void Fixture()
    {
        F.Application.EnableVisualStyles();
        F.Application.SetCompatibleTextRenderingDefault(false);
        var form = new TravelForm
        {
            Icon = Icon.ExtractAssociatedIcon(F.Application.ExecutablePath),
            Text = "RCEasyControl  ·  行程查询",
            ClientSize = new Size(610, 362),
            AutoScaleMode = F.AutoScaleMode.Dpi,
            AutoScaleDimensions = new SizeF(96, 96),
            BackColor = paper,
            StartPosition = F.FormStartPosition.Manual,
            Location = new Point(48, 92),
            Font = new Font("Microsoft YaHei UI", 11),
            FormBorderStyle = F.FormBorderStyle.FixedSingle,
            MaximizeBox = false
        };
        Func<string, int, int, int, bool, F.Label> label = (content, x, y, size, bold) => new F.Label
        {
            Text = content,
            AutoSize = true,
            Location = new Point(x, y),
            Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular),
            BackColor = Color.Transparent,
            ForeColor = ink,
            UseMnemonic = false
        };
        var title = label("行程查询", 40, 14, 14, true);
        title.BackColor = ink;
        title.ForeColor = Color.White;
        var note = label("离线练习", 485, 18, 11, false);
        note.BackColor = ink;
        note.ForeColor = Color.White;
        var prompt = label("目的地", 22, 74, 11, true);
        var field = new F.TextBox { AccessibleName = "目的地", Location = new Point(26, 103), Width = 402, Font = new Font("Microsoft YaHei UI", 16), MaxLength = 32, BorderStyle = F.BorderStyle.FixedSingle };
        var query = new F.Button { Text = "查询", Location = new Point(442, 101), Size = new Size(142, 40), FlatStyle = F.FlatStyle.Flat, BackColor = accent, ForeColor = ink, Font = new Font("Microsoft YaHei UI", 12, FontStyle.Bold) };
        query.FlatAppearance.BorderSize = 1;
        var direct = new F.CheckBox { Text = "只看直达", Location = new Point(26, 151), AutoSize = true };
        var result = label("等待查询", 42, 222, 15, true);
        result.BackColor = Color.White;
        var route = label("输入目的地后查询", 45, 291, 11, false);
        route.BackColor = Color.White;
        query.Click += (s, e) =>
        {
            var value = field.Text.Trim();
            form.complete = value.Length > 0;
            result.Text = form.complete ? "已查询 " + value : "请填写目的地";
            route.Text = form.complete ? (direct.Checked ? "直达" : "演示车次") + "     09:20 出发     10:32 到达" : "输入目的地后查询";
            form.Invalidate();
        };
        form.Controls.AddRange(new F.Control[] { title, note, prompt, field, query, direct, result, route });
        form.AcceptButton = query;
        F.Application.Run(form);
    }
    public static Process Spawn()
    {
        return Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--practice") { UseShellExecute = false });
    }
    public static Target Wait(Process p, CancellationToken ct)
    {
        for (int i = 0; i < 60 && !p.HasExited; i++)
        {
            ct.ThrowIfCancellationRequested();
            var t = Native.List(p.Id).FirstOrDefault(x => x.Pid == p.Id && x.Start == p.StartTime.ToUniversalTime().Ticks);
            if (t != null)
            {
                Thread.Sleep(140);
                ct.ThrowIfCancellationRequested();
                return t;
            }
            Thread.Sleep(80);
        }
        throw new Exception("未能打开练习窗口。");
    }
    public static void Close(Process p)
    {
        if (p == null)
            return;
        try
        {
            if (!p.HasExited)
            {
                p.Refresh();
                p.CloseMainWindow();
            }
        }
        catch (InvalidOperationException) { }
    }
}
