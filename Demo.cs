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
    static readonly Color ink = Color.FromArgb(0x1D, 0x1D, 0x1F), paper = Color.FromArgb(0xF6, 0xF7, 0xFA);
    static readonly Color secondary = Color.FromArgb(0x55, 0x5D, 0x6F), line = Color.FromArgb(0xDD, 0xE1, 0xE8);
    static readonly Color accent = Color.FromArgb(0x00, 0x66, 0xCC), tint = Color.FromArgb(0xE6, 0xF1, 0xFF);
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
            using (var border = new Pen(line))
            using (var card = new GraphicsPath())
            using (var rail = new Pen(line, 2))
            using (var stop = new Pen(Color.FromArgb(0xA7, 0xB2, 0xC4), 1.5f))
            using (var highlight = new SolidBrush(accent))
            using (var halo = new SolidBrush(tint))
            {
                g.FillRectangle(Brushes.White, 0, 0, 610, 58);
                g.DrawLine(border, 0, 57, 610, 57);
                DrawMark(g);

                card.AddArc(25, 205, 30, 30, 180, 90);
                card.AddArc(555, 205, 30, 30, 270, 90);
                card.AddArc(555, 300, 30, 30, 0, 90);
                card.AddArc(25, 300, 30, 30, 90, 90);
                card.CloseFigure();
                g.FillPath(Brushes.White, card);
                g.DrawPath(border, card);

                int x = complete ? 533 : 294;
                g.DrawLine(rail, 60, 275, 536, 275);
                for (int i = 0; i <= 4; i++)
                {
                    int pos = 60 + i * 119;
                    if (Math.Abs(pos - x) < 10) continue;
                    g.FillEllipse(Brushes.White, pos - 4, 271, 8, 8);
                    g.DrawEllipse(stop, pos - 4, 271, 8, 8);
                }
                g.FillEllipse(halo, x - 9, 266, 18, 18);
                g.FillEllipse(highlight, x - 5, 270, 10, 10);
            }
        }
        static void DrawMark(Graphics g)
        {
            using (var ribbon = new GraphicsPath())
            using (var transform = new Matrix(.72f, 0, 0, .72f, 13, 16))
            using (var brush = new LinearGradientBrush(new Point(14, 41), new Point(36, 17), Color.Black, Color.Black))
            {
                ribbon.AddBeziers(new[]
                {
                    new Point(6, 22), new Point(-2, 7), new Point(16, -2), new Point(26, 9),
                    new Point(35, 20), new Point(19, 37), new Point(7, 25), new Point(-1, 17),
                    new Point(9, 6), new Point(15, 11), new Point(20, 15), new Point(23, 24), new Point(29, 16)
                });
                ribbon.Transform(transform);
                brush.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { Color.FromArgb(0x04, 0x8C, 0xDA), Color.FromArgb(0x34, 0x67, 0xE8), Color.FromArgb(0x9D, 0x5D, 0xF0) },
                    Positions = new[] { 0f, .45f, 1f }
                };
                using (var stroke = new Pen(brush, 3.17f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawPath(stroke, ribbon);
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
        title.BackColor = Color.White;
        var note = label("离线练习", 485, 18, 11, false);
        note.BackColor = Color.White;
        note.ForeColor = secondary;
        var prompt = label("目的地", 22, 74, 11, true);
        var field = new F.TextBox { AccessibleName = "目的地", Location = new Point(26, 103), Width = 402, Font = new Font("Microsoft YaHei UI", 16), MaxLength = 32, BorderStyle = F.BorderStyle.FixedSingle };
        var query = new F.Button { Text = "查询", Location = new Point(442, 101), Size = new Size(142, 40), FlatStyle = F.FlatStyle.Flat, BackColor = accent, ForeColor = Color.White, Font = new Font("Microsoft YaHei UI", 12, FontStyle.Bold) };
        query.FlatAppearance.BorderSize = 1;
        query.FlatAppearance.BorderColor = accent;
        query.FlatAppearance.MouseOverBackColor = Color.FromArgb(0x00, 0x58, 0xB2);
        query.FlatAppearance.MouseDownBackColor = Color.FromArgb(0x00, 0x4A, 0x96);
        var direct = new F.CheckBox { Text = "只看直达", Location = new Point(26, 151), AutoSize = true };
        var result = label("等待查询", 42, 222, 15, true);
        result.BackColor = Color.White;
        var route = label("输入目的地后查询", 45, 291, 11, false);
        route.BackColor = Color.White;
        route.ForeColor = secondary;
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
