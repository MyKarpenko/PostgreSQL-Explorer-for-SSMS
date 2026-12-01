using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace SsmsPgExplorer.Query
{
    /// <summary>
    /// Plain-text SQL editor on top of the WinForms TextBox, fixing two of its defaults:
    /// <list type="bullet">
    /// <item>Paste: the native edit control only breaks lines on "\r\n", so text copied from Slack, browsers or
    /// Linux tools ("\n" only) landed on one row. Pasted text is normalised to "\r\n".</item>
    /// <item>Undo: the native control keeps a single undo step. This keeps a real undo / redo history, grouping
    /// consecutive typing into one step per word.</item>
    /// </list>
    /// </summary>
    internal sealed class SqlEditorBox : TextBox
    {
        private const int WM_PASTE = 0x0302;
        private const int WM_UNDO = 0x0304;
        private const int EM_UNDO = 0x00C7;
        private const int MaxSteps = 300;

        private struct State
        {
            public string Text;
            public int SelectionStart;
            public int SelectionLength;
        }

        private readonly List<State> _undo = new List<State>();
        private readonly List<State> _redo = new List<State>();
        private State _current;
        private bool _applying;
        private bool _typingBurst;
        private DateTime _lastEdit = DateTime.MinValue;

        public SqlEditorBox()
        {
            _current = Capture();
        }

        public bool CanUndoHistory => _undo.Count > 0;
        public bool CanRedoHistory => _redo.Count > 0;

        public static string NormalizeNewlines(string s) =>
            s == null ? null : s.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");

        /// <summary>Start a fresh history from the current text (e.g. after loading a script).</summary>
        public void ResetHistory()
        {
            _undo.Clear();
            _redo.Clear();
            _current = Capture();
            _typingBurst = false;
        }

        public void UndoStep()
        {
            if (_undo.Count == 0) return;
            _redo.Add(_current);
            _current = Pop(_undo);
            Apply(_current);
        }

        public void RedoStep()
        {
            if (_redo.Count == 0) return;
            _undo.Add(_current);
            _current = Pop(_redo);
            Apply(_current);
        }

        /// <summary>Insert text at the caret (replacing the selection) as one undo step, with newlines normalised.</summary>
        public void PasteText(string text)
        {
            if (string.IsNullOrEmpty(text) || ReadOnly) return;
            _typingBurst = false;
            SelectedText = NormalizeNewlines(text);
            _typingBurst = false;
            ScrollToCaret();
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_PASTE:
                    string clip = null;
                    try { if (Clipboard.ContainsText()) clip = Clipboard.GetText(); } catch { /* clipboard busy */ }
                    PasteText(clip);
                    return;
                case WM_UNDO:
                case EM_UNDO:
                    UndoStep();
                    m.Result = (IntPtr)1;
                    return;
            }
            base.WndProc(ref m);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.Z)) { UndoStep(); return true; }
            if (keyData == (Keys.Control | Keys.Y) || keyData == (Keys.Control | Keys.Shift | Keys.Z)) { RedoStep(); return true; }
            if (keyData == (Keys.Shift | Keys.Insert)) { PasteText(SafeClipboard()); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            if (!_applying) Record();
            base.OnTextChanged(e);
        }

        private void Record()
        {
            var now = Capture();
            if (now.Text == _current.Text) { _current = now; return; }
            var delta = now.Text.Length - _current.Text.Length;
            var singleChar = delta == 1 || delta == -1;
            var quick = (DateTime.UtcNow - _lastEdit).TotalMilliseconds < 1500;
            if (singleChar && _typingBurst && quick)
            {
                _current = now;     // same word: extend the step that is already on the stack
            }
            else
            {
                _undo.Add(_current);
                if (_undo.Count > MaxSteps) _undo.RemoveAt(0);
                _current = now;
            }
            _redo.Clear();
            _lastEdit = DateTime.UtcNow;
            // A typed space / newline / punctuation ends the word, so the next character starts a new step.
            var typed = delta == 1 && now.SelectionStart > 0 && now.SelectionStart <= now.Text.Length ? now.Text[now.SelectionStart - 1] : '\0';
            _typingBurst = singleChar && (delta == -1 || char.IsLetterOrDigit(typed) || typed == '_');
        }

        private void Apply(State s)
        {
            _applying = true;
            try
            {
                Text = s.Text;
                Select(Math.Min(s.SelectionStart, TextLength), Math.Min(s.SelectionLength, Math.Max(0, TextLength - s.SelectionStart)));
                ScrollToCaret();
            }
            finally { _applying = false; }
            _typingBurst = false;
        }

        private State Capture() => new State { Text = Text ?? "", SelectionStart = SelectionStart, SelectionLength = SelectionLength };

        private static State Pop(List<State> list)
        {
            var s = list[list.Count - 1];
            list.RemoveAt(list.Count - 1);
            return s;
        }

        private static string SafeClipboard()
        {
            try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; } catch { return null; }
        }
    }
}
