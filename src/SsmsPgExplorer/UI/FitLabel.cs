using System;
using System.Drawing;
using System.Windows.Forms;

namespace SsmsPgExplorer.UI
{
    /// <summary>
    /// A docked label whose height follows its wrapped text, font and padding. A fixed pixel height clips the text when
    /// Windows display scaling is above 100% (the font grows, the height doesn't) or when a long note wraps.
    /// </summary>
    internal class FitLabel : Label
    {
        private bool _fitting;

        public FitLabel() { AutoSize = false; }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Fit(); }
        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); Fit(); }
        protected override void OnPaddingChanged(EventArgs e) { base.OnPaddingChanged(e); Fit(); }
        protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); Fit(); }
        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); Fit(); }

        private void Fit()
        {
            if (_fitting || Width <= 0) return;
            _fitting = true;
            try
            {
                var width = Math.Max(1, ClientSize.Width - Padding.Horizontal);
                var text = string.IsNullOrEmpty(Text) ? " " : Text;
                var measured = TextRenderer.MeasureText(text, Font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
                var height = Math.Max(Font.Height, measured.Height) + Padding.Vertical + 2;
                if (Height != height) Height = height;
            }
            finally { _fitting = false; }
        }
    }
}
