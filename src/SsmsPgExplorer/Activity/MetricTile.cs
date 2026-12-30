using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using SsmsPgExplorer.UI;

namespace SsmsPgExplorer.Activity
{
    /// <summary>Activity Monitor overview tile: title, current value, detail line and a sparkline of the recent values.</summary>
    internal sealed class MetricTile : Control
    {
        private readonly Queue<double> _history = new Queue<double>();
        private const int Points = 60;

        public string Title { get; }
        public string Value { get; private set; } = "-";
        public string Detail { get; private set; } = "";
        /// <summary>Fixed top of the sparkline (100 for percentages); null = scale to the largest recent value.</summary>
        public double? Max { get; set; }
        public Color Accent { get; set; } = Color.FromArgb(0, 122, 204);
        public bool Warn { get; private set; }

        public MetricTile(string title)
        {
            Title = title;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            var s = DeviceDpi / 96f;
            Size = new Size((int)(178 * s), (int)(86 * s));
            Margin = new Padding((int)(4 * s));
        }

        public void Set(string value, string detail, double? point, bool warn = false, string tooltip = null)
        {
            Value = value ?? "-"; Detail = detail ?? ""; Warn = warn;
            if (point.HasValue && !double.IsNaN(point.Value) && !double.IsInfinity(point.Value))
            {
                _history.Enqueue(point.Value);
                while (_history.Count > Points) _history.Dequeue();
            }
            if (tooltip != null) _tip.SetToolTip(this, tooltip);
            Invalidate();
        }

        public void Clear() { _history.Clear(); Invalidate(); }

        /// <summary>Recent points, oldest first (UI thread).</summary>
        internal double[] History => _history.ToArray();

        private readonly ToolTip _tip = new ToolTip();

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var back = Theme.IsDark ? Theme.Blend(Theme.Background, Color.White, 0.05f) : Theme.Blend(Theme.Background, Color.Black, 0.03f);
            using (var b = new SolidBrush(back)) g.FillRectangle(b, ClientRectangle);
            using (var p = new Pen(Warn ? Color.DarkOrange : Theme.Border)) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);

            var s = DeviceDpi / 96f;
            var pad = (int)(8 * s);
            using (var title = new Font(Font.FontFamily, 8.5f))
            using (var big = new Font(Font.FontFamily, 14f, FontStyle.Bold))
            using (var small = new Font(Font.FontFamily, 8f))
            using (var gray = new SolidBrush(Theme.GrayText))
            using (var text = new SolidBrush(Warn ? Color.DarkOrange : Theme.Text))
            {
                g.DrawString(Title, title, gray, pad, pad * 0.6f);
                g.DrawString(Value, big, text, pad - 2, pad * 0.6f + title.Height);
                var detailTop = pad * 0.6f + title.Height + big.Height;
                g.DrawString(Detail, small, gray, new RectangleF(pad, detailTop, Width - 2 * pad, small.Height + 2), new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });

                // Sparkline across the bottom.
                var pts = _history.ToArray();
                if (pts.Length >= 2)
                {
                    var top = (int)(detailTop + small.Height + 3);
                    var h = Height - top - 4;
                    if (h < 6) return;
                    var max = Max ?? Math.Max(pts.Max(), 1e-9);
                    var step = (Width - 2f * pad) / (Points - 1);
                    var x0 = Width - pad - step * (pts.Length - 1);
                    var line = pts.Select((v, i) => new PointF(x0 + i * step, top + h - (float)(Math.Min(v, max) / max) * h)).ToArray();
                    using (var fill = new GraphicsPath())
                    {
                        fill.AddLines(line);
                        fill.AddLine(line[line.Length - 1], new PointF(line[line.Length - 1].X, top + h));
                        fill.AddLine(new PointF(line[line.Length - 1].X, top + h), new PointF(line[0].X, top + h));
                        fill.CloseFigure();
                        using (var b = new SolidBrush(Color.FromArgb(50, Accent))) g.FillPath(b, fill);
                    }
                    using (var p = new Pen(Accent, 1.5f * s)) g.DrawLines(p, line);
                }
            }
        }

        public static string Bytes(double? b)
        {
            if (b == null) return "-";
            var v = b.Value; string[] u = { "B", "KB", "MB", "GB", "TB", "PB" };
            var i = 0;
            while (Math.Abs(v) >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return (i == 0 ? v.ToString("0") : v.ToString(v >= 100 ? "0" : v >= 10 ? "0.0" : "0.00")) + " " + u[i];
        }

        public static string Rate(double? bps) => bps == null ? "-" : Bytes(bps) + "/s";
    }
}
