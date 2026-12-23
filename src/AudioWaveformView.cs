using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace DownloadSearchAudio
{
    internal sealed class AudioWaveformView : Control
    {
        private enum Drag { None, Start, End, Range, Scroll }

        private AudioWaveform _wave;
        private double _viewStart;
        private double _viewLength;
        private double _selectionStart;
        private double _selectionEnd;
        private double? _playhead;
        private double _dragOrigin;
        private int _scrollGrab;
        private Drag _drag;

        public AudioWaveformView()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Theme.Input;
            AccessibleName = "Audio waveform";
            Text = AccessibleName;
            TabStop = true;
        }

        public event Action<double, double> RangeChanged;
        private Rectangle Plot => new(8, 7, Math.Max(1, Width - 16), Math.Max(1, Height - 42));
        private Rectangle Track => new(8, Height - 13, Math.Max(1, Width - 16), 7);
        private bool Zoomed => _wave != null && _viewLength < _wave.Duration - 0.000001;

        public void SetWaveform(AudioWaveform wave)
        {
            _wave = wave;
            _viewStart = 0;
            _viewLength = wave?.Duration ?? 0;
            SetRange(0, _viewLength);
            SetPlayhead(null);
        }

        public void SetRange(double start, double end)
        {
            _selectionStart = start;
            _selectionEnd = end;
            Invalidate();
        }

        public void SetPlayhead(double? time)
        {
            _playhead = time;
            Invalidate();
        }

        public void Reveal(double time)
        {
            if (time < _viewStart || time >= _viewStart + _viewLength)
                SetViewStart(time - _viewLength * 0.1);
        }

        private double TimeAt(int x)
        {
            Rectangle plot = Plot;
            return _viewStart + Math.Clamp((x - plot.Left) / (double)Math.Max(1, plot.Width - 1), 0, 1) * _viewLength;
        }

        private int PositionOf(double time) =>
            Plot.Left + (int)Math.Round((time - _viewStart) / _viewLength * Math.Max(1, Plot.Width - 1));

        private Rectangle ScrollThumb()
        {
            Rectangle track = Track;
            if (!Zoomed) return track;
            int width = Math.Min(track.Width, Math.Max(20, (int)(track.Width * _viewLength / _wave.Duration)));
            int left = track.Left + (int)Math.Round((track.Width - width) * _viewStart / (_wave.Duration - _viewLength));
            return new Rectangle(left, track.Top, width, track.Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Rectangle plot = Plot;
            if (Width < 40 || Height < 45) return;
            using var border = new Pen(Theme.Border);
            e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            if (_wave == null)
            {
                TextRenderer.DrawText(e.Graphics, "Open an audio file to display its waveform.", Theme.Small, plot, Theme.Dim,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }

            int startX = PositionOf(_selectionStart);
            int endX = PositionOf(_selectionEnd);
            int from = Math.Clamp(startX, plot.Left, plot.Right);
            int to = Math.Clamp(endX, plot.Left, plot.Right);
            using var selectedBackground = new SolidBrush(Color.FromArgb(46, Theme.Green));
            e.Graphics.FillRectangle(selectedBackground, from, plot.Top, Math.Max(0, to - from), plot.Height);
            int middle = plot.Top + plot.Height / 2;
            e.Graphics.DrawLine(border, plot.Left, middle, plot.Right - 1, middle);

            using var inactive = new Pen(Theme.Faint);
            using var active = new Pen(Theme.Green);
            for (int x = plot.Left; x < plot.Right; x++)
            {
                AudioPeak peak = _wave.PeakBetween(TimeAt(x), TimeAt(x + 1));
                int high = middle - peak.Max * (plot.Height / 2 - 2) / 32768;
                int low = middle - peak.Min * (plot.Height / 2 - 2) / 32768;
                e.Graphics.DrawLine(x >= startX && x <= endX ? active : inactive, x, high, x, Math.Max(high + 1, low));
            }

            DrawMarker(e.Graphics, plot, startX, true);
            DrawMarker(e.Graphics, plot, endX, false);
            if (_playhead is double time)
            {
                int x = PositionOf(time);
                if (x >= plot.Left && x < plot.Right)
                {
                    using var light = new Pen(Theme.Light);
                    e.Graphics.DrawLine(light, x, plot.Top, x, plot.Bottom);
                }
            }

            DrawTimeline(e.Graphics, plot, border);
            using var track = new SolidBrush(Theme.Card);
            using var thumb = new SolidBrush(Zoomed ? Theme.Dim : Theme.Border);
            e.Graphics.FillRectangle(track, Track);
            e.Graphics.FillRectangle(thumb, ScrollThumb());
        }

        private static void DrawMarker(Graphics g, Rectangle plot, int x, bool start)
        {
            if (x < plot.Left || x >= plot.Right) return;
            using var line = new Pen(Theme.GreenText, 2);
            using var fill = new SolidBrush(Theme.GreenText);
            g.DrawLine(line, x, plot.Top, x, plot.Bottom);
            int tip = Math.Clamp(x + (start ? 7 : -7), plot.Left, plot.Right - 1);
            if (tip == x) tip = x + (start ? -7 : 7);
            g.FillPolygon(fill, new[] { new Point(x, plot.Top), new Point(tip, plot.Top), new Point(x, plot.Top + 8) });
        }

        private void DrawTimeline(Graphics g, Rectangle plot, Pen pen)
        {
            g.DrawLine(pen, plot.Left, plot.Bottom, plot.Right, plot.Bottom);
            double minimumStep = _viewLength / Math.Max(1, plot.Width / 94);
            double step = Math.Pow(10, Math.Floor(Math.Log10(minimumStep)));
            if (step * 5 < minimumStep) step *= 10;
            else if (step * 2 < minimumStep) step *= 5;
            else if (step < minimumStep) step *= 2;
            double first = Math.Ceiling(_viewStart / step - 0.0000001) * step;
            for (double time = first; time <= _viewStart + _viewLength + 0.0000001; time += step)
            {
                int x = PositionOf(time);
                g.DrawLine(pen, x, plot.Bottom, x, plot.Bottom + 4);
                string format = step < 0.1 ? @"hh\:mm\:ss\.fff" : step < 1 ? @"hh\:mm\:ss\.f" : @"hh\:mm\:ss";
                string label = TimeSpan.FromSeconds(Math.Max(0, time)).ToString(format, CultureInfo.InvariantCulture);
                TextRenderer.DrawText(g, label, Theme.Small,
                    new Rectangle(Math.Clamp(x - 43, plot.Left, Math.Max(plot.Left, plot.Right - 86)), plot.Bottom + 4, 86, 17),
                    Theme.Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_wave == null || e.Delta == 0 || _drag != Drag.None) return;
            if (e is HandledMouseEventArgs handled) handled.Handled = true;
            double turns = e.Delta / (double)SystemInformation.MouseWheelScrollDelta;
            if ((ModifierKeys & Keys.Shift) != 0)
            {
                SetViewStart(_viewStart - turns * _viewLength * 0.2);
                return;
            }

            double anchor = TimeAt(e.X);
            double fraction = (anchor - _viewStart) / _viewLength;
            double minimum = Math.Min(0.25, _wave.Duration);
            _viewLength = Math.Clamp(_viewLength * Math.Pow(1.6, -turns), minimum, _wave.Duration);
            SetViewStart(anchor - fraction * _viewLength);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_wave == null || e.Button != MouseButtons.Left) return;
            Focus();
            if (Zoomed && e.Y >= Track.Top - 4 && e.Y < Height)
            {
                Rectangle thumb = ScrollThumb();
                _scrollGrab = e.X >= thumb.Left && e.X < thumb.Right ? e.X - thumb.Left : thumb.Width / 2;
                _drag = Drag.Scroll;
                ScrollTo(e.X);
            }
            else if (Plot.Contains(e.Location))
            {
                _drag = HitMarker(e.X);
                if (_drag == Drag.None)
                {
                    _drag = Drag.Range;
                    _dragOrigin = TimeAt(e.X);
                }
            }
            Capture = _drag != Drag.None;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_wave == null) return;
            if (_drag == Drag.Scroll) ScrollTo(e.X);
            else if (_drag != Drag.None) MoveSelection(e.X);
            Cursor = _drag is Drag.Start or Drag.End || (Plot.Contains(e.Location) && HitMarker(e.X) != Drag.None)
                ? Cursors.SizeWE : Plot.Contains(e.Location) ? Cursors.Cross : Cursors.Default;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_drag is Drag.Start or Drag.End or Drag.Range) MoveSelection(e.X);
            _drag = Drag.None;
            Capture = false;
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) _drag = Drag.None;
        }

        private Drag HitMarker(int x)
        {
            Rectangle plot = Plot;
            int start = PositionOf(_selectionStart);
            int end = PositionOf(_selectionEnd);
            int startDistance = start >= plot.Left && start < plot.Right ? Math.Abs(x - start) : int.MaxValue;
            int endDistance = end >= plot.Left && end < plot.Right ? Math.Abs(x - end) : int.MaxValue;
            if (Math.Min(startDistance, endDistance) > 8) return Drag.None;
            if (startDistance == endDistance) return x <= start ? Drag.Start : Drag.End;
            return startDistance < endDistance ? Drag.Start : Drag.End;
        }

        private void MoveSelection(int x)
        {
            if (x < Plot.Left || x >= Plot.Right) SetViewStart(_viewStart + (x < Plot.Left ? -0.03 : 0.03) * _viewLength);
            double time = TimeAt(x);
            double minimum = Math.Min(0.001, _wave.Duration);
            if (_drag == Drag.Start) RangeChanged?.Invoke(Math.Clamp(time, 0, Math.Max(0, _selectionEnd - minimum)), _selectionEnd);
            if (_drag == Drag.End) RangeChanged?.Invoke(_selectionStart, Math.Clamp(time, Math.Min(_wave.Duration, _selectionStart + minimum), _wave.Duration));
            if (_drag == Drag.Range && Math.Abs(time - _dragOrigin) >= minimum)
                RangeChanged?.Invoke(Math.Min(_dragOrigin, time), Math.Max(_dragOrigin, time));
        }

        private void ScrollTo(int mouseX)
        {
            Rectangle thumb = ScrollThumb();
            int available = Math.Max(1, Track.Width - thumb.Width);
            SetViewStart((_wave.Duration - _viewLength) * (mouseX - Track.Left - _scrollGrab) / available);
        }

        private void SetViewStart(double start)
        {
            _viewStart = Math.Clamp(start, 0, Math.Max(0, _wave.Duration - _viewLength));
            Invalidate();
        }
    }
}
