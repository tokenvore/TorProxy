using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TorUploadTray
{
    internal sealed class SettingsForm : Form
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);

        private readonly ISettingsHost _owner;
        private readonly string _root;
        private readonly AppRouteSettings _settings;
        private readonly List<AppEntry> _apps;
        private readonly Dictionary<string, Bitmap> _icons = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        private readonly Panel _viewport;
        private readonly FlowLayoutPanel _list;
        private readonly DarkScrollBar _scroll;
        private readonly TextBox _search;
        private readonly Label _selectedLabel;
        private readonly Label _status;
        private readonly FlatButton _launchButton;
        private readonly Icon _windowIcon;
        private readonly ListWheelFilter _wheelFilter;
        private int _scrollValue;

        public SettingsForm(ISettingsHost owner, string root)
        {
            _owner = owner;
            _root = root;
            _settings = AppRouting.Settings;
            _apps = AppCatalog.Load(root, _settings.Selected);

            Text = "TorProxy — Настройки";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            ShowInTaskbar = true;
            MaximizeBox = false;
            MinimizeBox = true;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(500, 680);
            BackColor = Color.FromArgb(23, 24, 28);
            ForeColor = Color.FromArgb(236, 239, 244);
            Font = new Font("Segoe UI", 9F);
            KeyPreview = true;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            _windowIcon = new Icon(Path.Combine(root, "tray-on.ico"));
            Icon = _windowIcon;

            Label title = new Label();
            title.Text = "Настройки";
            title.Font = new Font("Segoe UI", 17F, FontStyle.Bold);
            title.ForeColor = Color.FromArgb(246, 248, 252);
            title.AutoSize = false;
            title.Location = new Point(24, 18);
            title.Size = new Size(260, 34);
            title.BackColor = BackColor;
            Controls.Add(title);

            Label subtitle = new Label();
            subtitle.Text = "TorProxy  ·  приложения и сайты через Tor";
            subtitle.Font = new Font("Segoe UI", 8.5F);
            subtitle.ForeColor = Color.FromArgb(137, 144, 158);
            subtitle.AutoSize = false;
            subtitle.Location = new Point(25, 51);
            subtitle.Size = new Size(380, 20);
            subtitle.BackColor = BackColor;
            Controls.Add(subtitle);

            Label appsTitle = new Label();
            appsTitle.Text = "ПРИЛОЖЕНИЯ ЧЕРЕЗ TOR";
            appsTitle.Font = new Font("Segoe UI", 8F, FontStyle.Bold);
            appsTitle.ForeColor = Color.FromArgb(120, 128, 143);
            appsTitle.AutoSize = false;
            appsTitle.Location = new Point(24, 86);
            appsTitle.Size = new Size(250, 18);
            appsTitle.BackColor = BackColor;
            Controls.Add(appsTitle);

            _selectedLabel = new Label();
            _selectedLabel.AutoSize = false;
            _selectedLabel.TextAlign = ContentAlignment.MiddleRight;
            _selectedLabel.Font = new Font("Segoe UI", 8F, FontStyle.Bold);
            _selectedLabel.ForeColor = Color.FromArgb(55, 200, 148);
            _selectedLabel.Location = new Point(322, 86);
            _selectedLabel.Size = new Size(154, 18);
            _selectedLabel.BackColor = BackColor;
            _selectedLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            Controls.Add(_selectedLabel);

            Panel searchPanel = new Panel();
            searchPanel.BackColor = Color.FromArgb(35, 38, 46);
            searchPanel.Location = new Point(24, 110);
            searchPanel.Size = new Size(452, 36);
            searchPanel.Region = new Region(UiUtil.RoundRect(new Rectangle(0, 0, 452, 36), 9));
            searchPanel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            searchPanel.Resize += delegate
            {
                searchPanel.Region = new Region(UiUtil.RoundRect(new Rectangle(0, 0, searchPanel.Width, searchPanel.Height), 9));
            };
            Controls.Add(searchPanel);

            _search = new TextBox();
            _search.BorderStyle = BorderStyle.None;
            _search.BackColor = Color.FromArgb(35, 38, 46);
            _search.ForeColor = Color.FromArgb(236, 239, 244);
            _search.Font = new Font("Segoe UI", 10F);
            _search.Location = new Point(13, 8);
            _search.Width = 424;
            _search.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _search.TextChanged += delegate { ApplyFilter(); };
            searchPanel.Controls.Add(_search);
            searchPanel.Click += delegate { _search.Focus(); };
            HandleCreated += delegate { SendMessage(_search.Handle, 0x1501, (IntPtr)1, "Поиск приложений…"); };

            _viewport = new Panel();
            _viewport.Location = new Point(24, 155);
            _viewport.Size = new Size(434, 380);
            _viewport.BackColor = BackColor;
            _viewport.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(_viewport);

            _list = new FlowLayoutPanel();
            _list.Location = new Point(0, 0);
            _list.AutoSize = true;
            _list.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _list.BackColor = BackColor;
            _list.FlowDirection = FlowDirection.TopDown;
            _list.WrapContents = false;
            _list.AutoScroll = false;
            _list.Padding = new Padding(0);
            _list.Margin = new Padding(0);
            _list.Resize += delegate { ResizeRows(); UpdateScrollbar(); };
            _viewport.Controls.Add(_list);

            _scroll = new DarkScrollBar();
            _scroll.Location = new Point(466, 155);
            _scroll.Size = new Size(10, 380);
            _scroll.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Right;
            _scroll.BackColor = BackColor;
            _scroll.ScrollRequested += delegate { ScrollTo(_scroll.ScrollValue); };
            Controls.Add(_scroll);

            Label note = new Label();
            note.AutoSize = false;
            note.Location = new Point(24, 545);
            note.Size = new Size(452, 38);
            note.Font = new Font("Segoe UI", 8.75F);
            note.ForeColor = Color.FromArgb(157, 164, 178);
            note.BackColor = BackColor;
            note.Text = "Трафик пойдёт через Tor после перезапуска приложения.\nИгры и звонки могут не работать.";
            note.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(note);

            _launchButton = new FlatButton();
            _launchButton.Text = "Перезапустить выбранные";
            _launchButton.Font = new Font("Segoe UI", 10.5F, FontStyle.Bold);
            _launchButton.NormalBack = Color.FromArgb(55, 200, 148);
            _launchButton.HoverBack = Color.FromArgb(79, 219, 172);
            _launchButton.PressedBack = Color.FromArgb(42, 162, 119);
            _launchButton.ForeColor = Color.FromArgb(7, 30, 23);
            _launchButton.Location = new Point(24, 592);
            _launchButton.Size = new Size(452, 50);
            _launchButton.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _launchButton.Click += delegate { _owner.RestartSelectedApps(); };
            Controls.Add(_launchButton);

            _status = new Label();
            _status.AutoSize = false;
            _status.Location = new Point(24, 650);
            _status.Size = new Size(452, 20);
            _status.Font = new Font("Segoe UI", 8.5F);
            _status.ForeColor = Color.FromArgb(137, 144, 158);
            _status.BackColor = BackColor;
            _status.Text = "";
            _status.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(_status);

            KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) { e.Handled = true; Close(); } };
            Load += delegate { MinimumSize = Size; };
            Shown += delegate
            {
                ApplyDarkChrome();
                Application.AddMessageFilter(_wheelFilter);
                _list.PerformLayout();
                ScrollTo(0);
                _search.Focus();
                RefreshStatus();
            };

            _wheelFilter = new ListWheelFilter(this);
            ApplyFilter();
            RefreshStatus();
        }

        public void SetStatus(string text, bool success)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { try { BeginInvoke(new Action<string, bool>(SetStatus), text, success); } catch { } return; }
            _status.Text = text ?? "";
            _status.ForeColor = success ? Color.FromArgb(55, 200, 148) : Color.FromArgb(221, 170, 91);
        }

        public void RefreshStatus()
        {
            if (IsDisposed) return;
            int n = _settings.Selected.Count;
            _selectedLabel.Text = "ВЫБРАНО: " + n.ToString(CultureInfo.InvariantCulture);
            _launchButton.Enabled = n > 0;
            if (_owner.RouteEnabled)
            {
                _status.Text = "Tor включён · выбрано приложений: " + n.ToString(CultureInfo.InvariantCulture);
                _status.ForeColor = Color.FromArgb(55, 200, 148);
            }
            else
            {
                _status.Text = "Tor выключен · включи маршрут в трее";
                _status.ForeColor = Color.FromArgb(221, 170, 91);
            }
        }

        private void OnBrowse(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "Выберите приложение для работы через Tor";
                dlg.Filter = "Программы (*.exe)|*.exe|Все файлы (*.*)|*.*";
                dlg.CheckFileExists = true;
                dlg.Multiselect = true;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                foreach (string path in dlg.FileNames)
                {
                    string full = Path.GetFullPath(path);
                    if (!_settings.Selected.Contains(full))
                    {
                        _settings.Selected.Add(full);
                        AppEntry entry = AppCatalog.MakeEntry(full, _root);
                        bool exists = false;
                        foreach (AppEntry a in _apps) if (string.Equals(a.Path, full, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
                        if (!exists) _apps.Add(entry);
                    }
                }
                _settings.Save(_root);
                _apps.Sort(delegate(AppEntry a, AppEntry b) { return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase); });
                if (_search.Text.Length > 0) _search.Text = ""; else ApplyFilter();
                RefreshStatus();
            }
        }

        private void ApplyFilter()
        {
            _list.SuspendLayout();
            try
            {
                List<Control> old = new List<Control>();
                foreach (Control c in _list.Controls) old.Add(c);
                _list.Controls.Clear();
                foreach (Control c in old)
                {
                    try { c.Dispose(); } catch { }
                }

                FlatButton add = new FlatButton();
                add.Text = "＋  Добавить своё приложение";
                add.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
                add.NormalBack = Color.FromArgb(39, 43, 52);
                add.HoverBack = Color.FromArgb(53, 58, 70);
                add.PressedBack = Color.FromArgb(30, 34, 42);
                add.ForeColor = Color.FromArgb(222, 231, 244);
                add.Height = 40;
                add.Width = Math.Max(200, _viewport.ClientSize.Width - 20);
                add.Margin = new Padding(0, 0, 0, 6);
                add.Click += OnBrowse;
                _list.Controls.Add(add);

                string q = _search.Text == null ? "" : _search.Text.Trim();
                int shown = 0;
                foreach (AppEntry app in _apps)
                {
                    if (q.Length > 0 &&
                        app.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0 &&
                        app.Path.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    Bitmap icon = GetIcon(app.Path);
                    AppRow row = new AppRow(app, icon, _settings.Selected.Contains(app.Path));
                    row.Width = Math.Max(200, _viewport.ClientSize.Width - 20);
                    row.Toggled += OnRowToggled;
                    _list.Controls.Add(row);
                    shown++;
                }
                if (shown == 0)
                {
                    Label empty = new Label();
                    empty.AutoSize = false;
                    empty.Size = new Size(410, 46);
                    empty.Margin = new Padding(0, 16, 0, 0);
                    empty.Font = new Font("Segoe UI", 9F);
                    empty.ForeColor = Color.FromArgb(130, 137, 151);
                    empty.BackColor = BackColor;
                    empty.Text = q.Length == 0
                        ? "Приложения не найдены — нажми «Добавить своё приложение»."
                        : "Ничего не найдено. Попробуй другое имя или добавь .exe вручную.";
                    _list.Controls.Add(empty);
                }
            }
            finally { _list.ResumeLayout(); }
            _list.PerformLayout();
            ScrollTo(0);
            RefreshStatus();
        }

        private void ResizeRows()
        {
            foreach (Control c in _list.Controls)
            {
                if (c is AppRow || c is FlatButton) c.Width = Math.Max(200, _viewport.ClientSize.Width - 20);
            }
        }

        private void OnRowToggled(object sender, EventArgs e)
        {
            AppRow row = (AppRow)sender;
            if (row.Selected) _settings.Selected.Add(row.AppPath);
            else _settings.Selected.Remove(row.AppPath);
            _settings.Save(_root);
            RefreshStatus();
        }

        private Bitmap GetIcon(string path)
        {
            if (_icons.ContainsKey(path)) return _icons[path];
            Bitmap bmp = null;
            try
            {
                using (Icon ico = Icon.ExtractAssociatedIcon(path)) if (ico != null) bmp = ico.ToBitmap();
            }
            catch { }
            _icons[path] = bmp;
            return bmp;
        }

        private static int ColorRef(Color c)
        {
            return c.R | (c.G << 8) | (c.B << 16);
        }

        private void ApplyDarkChrome()
        {
            try
            {
                int dark = 1;
                int hr = DwmSetWindowAttribute(Handle, 20, ref dark, 4);
                if (hr != 0) DwmSetWindowAttribute(Handle, 19, ref dark, 4);
                int caption = ColorRef(BackColor);
                int captionText = ColorRef(Color.FromArgb(246, 248, 252));
                int border = ColorRef(Color.FromArgb(51, 55, 66));
                DwmSetWindowAttribute(Handle, 35, ref caption, 4);
                DwmSetWindowAttribute(Handle, 36, ref captionText, 4);
                DwmSetWindowAttribute(Handle, 34, ref border, 4);
            }
            catch { }
        }

        private int MaxListScroll
        {
            get
            {
                if (_list == null || _viewport == null) return 0;
                return Math.Max(0, _list.Height - _viewport.ClientSize.Height);
            }
        }

        private void ScrollBy(int delta)
        {
            if (delta == 0) return;
            ScrollTo(_scrollValue + delta);
        }

        private void ScrollTo(int value)
        {
            if (_list == null || _viewport == null || _scroll == null) return;
            int maxValue = MaxListScroll;
            _scrollValue = Math.Max(0, Math.Min(maxValue, value));
            _list.Top = -_scrollValue;
            _scroll.Visible = maxValue > 0;
            _scroll.SetScroll(_scrollValue, maxValue, Math.Max(1, _viewport.ClientSize.Height));
        }

        private void UpdateScrollbar()
        {
            ScrollTo(_scrollValue);
        }

        private bool IsListArea(Point screenPoint)
        {
            if (_viewport == null || _scroll == null) return false;
            if (_viewport.RectangleToScreen(_viewport.ClientRectangle).Contains(screenPoint)) return true;
            return _scroll.Visible && _scroll.RectangleToScreen(_scroll.ClientRectangle).Contains(screenPoint);
        }

        private sealed class ListWheelFilter : IMessageFilter
        {
            private readonly SettingsForm _form;

            public ListWheelFilter(SettingsForm form)
            {
                _form = form;
            }

            public bool PreFilterMessage(ref Message message)
            {
                if (message.Msg != 0x020A || _form.IsDisposed || !_form.Visible) return false;
                long lp = message.LParam.ToInt64();
                int x = unchecked((short)(lp & 0xFFFF));
                int y = unchecked((short)((lp >> 16) & 0xFFFF));
                if (!_form.IsListArea(new Point(x, y))) return false;
                int delta = unchecked((short)((long)message.WParam >> 16));
                if (delta != 0) _form.ScrollBy(-delta);
                return true;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { Application.RemoveMessageFilter(_wheelFilter); } catch { }
                foreach (Bitmap b in _icons.Values) { try { if (b != null) b.Dispose(); } catch { } }
                _icons.Clear();
                try { _windowIcon.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class DarkScrollBar : Control
    {
        private int _value;
        private int _maxValue;
        private int _viewport = 1;
        private bool _dragging;
        private bool _hover;
        private int _dragOffset;

        public event EventHandler ScrollRequested;

        public DarkScrollBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = false;
            Cursor = Cursors.Default;
            Width = 10;
        }

        public int ScrollValue { get { return _value; } }

        public void SetScroll(int value, int maxValue, int viewport)
        {
            value = Math.Max(0, Math.Min(maxValue, value));
            viewport = Math.Max(1, viewport);
            if (_value == value && _maxValue == maxValue && _viewport == viewport) return;
            _value = value;
            _maxValue = maxValue;
            _viewport = viewport;
            Invalidate();
        }

        private int ThumbHeight
        {
            get
            {
                if (_maxValue <= 0) return Height;
                long content = (long)_maxValue + _viewport;
                return Math.Max(26, (int)((long)Height * _viewport / Math.Max(1, content)));
            }
        }

        private Rectangle ThumbRect()
        {
            int thumbHeight = Math.Min(Height, ThumbHeight);
            int travel = Height - thumbHeight;
            int y = _maxValue > 0 ? (int)Math.Round((double)travel * _value / _maxValue) : 0;
            return new Rectangle(2, y, Math.Max(2, Width - 4), thumbHeight);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (_maxValue <= 0) return;
            using (GraphicsPath track = UiUtil.RoundRect(new Rectangle(2, 0, Math.Max(2, Width - 4), Height), 3))
            using (SolidBrush trackBrush = new SolidBrush(Color.FromArgb(30, 33, 40)))
                g.FillPath(trackBrush, track);
            Color thumbColor = _dragging ? Color.FromArgb(94, 102, 120) : (_hover ? Color.FromArgb(82, 90, 106) : Color.FromArgb(67, 74, 89));
            using (GraphicsPath thumb = UiUtil.RoundRect(ThumbRect(), 3))
            using (SolidBrush thumbBrush = new SolidBrush(thumbColor))
                g.FillPath(thumbBrush, thumb);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hover = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || _maxValue <= 0) return;
            Rectangle thumb = ThumbRect();
            if (thumb.Contains(e.Location))
            {
                _dragging = true;
                _dragOffset = e.Y - thumb.Top;
                Capture = true;
                Invalidate();
            }
            else
            {
                int page = Math.Max(1, _viewport - 48);
                RequestValue(e.Y < thumb.Top ? _value - page : _value + page);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging || _maxValue <= 0) return;
            int travel = Height - Math.Min(Height, ThumbHeight);
            if (travel <= 0) return;
            int top = Math.Max(0, Math.Min(travel, e.Y - _dragOffset));
            int value = (int)Math.Round((double)top * _maxValue / travel);
            RequestValue(value);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            _dragging = false;
            Capture = false;
            Invalidate();
        }

        private void RequestValue(int value)
        {
            value = Math.Max(0, Math.Min(_maxValue, value));
            if (value == _value) return;
            _value = value;
            Invalidate();
            if (ScrollRequested != null) ScrollRequested(this, EventArgs.Empty);
        }
    }
}
