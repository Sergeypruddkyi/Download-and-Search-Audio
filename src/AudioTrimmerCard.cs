using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DownloadSearchAudio
{
    internal sealed class AudioTrimmerCard : Card
    {
        public const int CollapsedHeight = 58;
        public const int ExpandedHeight = 330;
        private const AnchorStyles Stretch = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
        private const AnchorStyles AlignRight = AnchorStyles.Top | AnchorStyles.Right;
        private readonly AudioPreviewPlayer _player;
        private readonly Func<string> _defaultOpenFolder;
        private readonly Panel _body;
        private readonly RoundedButton _toggle;
        private readonly InputBox _path;
        private readonly RoundedButton _open;
        private readonly AudioWaveformView _waveView;
        private readonly InputBox _start;
        private readonly InputBox _end;
        private readonly InputBox _duration;
        private readonly RoundedButton _play;
        private readonly RoundedButton _stop;
        private readonly DarkCombo _format;
        private readonly RoundedButton _save;
        private readonly Label _status;
        private readonly System.Windows.Forms.Timer _playTimer;
        private readonly ToolTip _tips = new();
        private readonly CancellationTokenSource _lifetime = new();
        private CancellationTokenSource _loadCancellation;
        private Task _loadTask = Task.CompletedTask;
        private Task _saveTask = Task.CompletedTask;
        private string _source;
        private string _pendingDownload;
        private AudioWaveform _wave;
        private bool _loadStarted;
        private bool _protectSource;
        private bool _showingDialog;
        private bool _saving;
        private bool _startingPlayback;
        private bool _playing;
        private bool _interrupting;
        private bool _syncingTimes;
        private double _previewStart;
        private double _startTime;
        private double _endTime;

        public AudioTrimmerCard(AudioPreviewPlayer player, int width, Func<string> defaultOpenFolder)
        {
            _player = player;
            _defaultOpenFolder = defaultOpenFolder;
            Size = new Size(width, CollapsedHeight);
            MainForm.BuildCardHeader(this, "\uE8C6", "Audio Trimmer", "Select and save an audio fragment");

            _toggle = MakeButton(this, "", width - 50, 14, 36, 30, anchor: AlignRight);
            _toggle.GlyphFont = Theme.GlyphSmall;
            _toggle.GlyphOnly = true;
            _toggle.TabStop = true;
            _toggle.PreviewKeyDown += (_, e) =>
            {
                if (e.KeyCode is Keys.Space or Keys.Enter) e.IsInputKey = true;
            };
            _toggle.KeyDown += (_, e) =>
            {
                if (e.KeyCode is not (Keys.Space or Keys.Enter)) return;
                e.SuppressKeyPress = true;
                Toggle();
            };
            _toggle.Click += (_, _) => Toggle();
            UpdateToggle();

            _body = new Panel { Visible = false, BackColor = Theme.Card, Anchor = Stretch };
            _body.SetBounds(0, CollapsedHeight, width, ExpandedHeight - CollapsedHeight);
            Controls.Add(_body);
            _path = MakeInput(14, 0, width - 140, 30, "Source audio file", readOnly: true);
            _path.Anchor = Stretch;
            _path.Inner.PlaceholderText = "No audio file selected";
            _open = MakeButton(_body, "Open File", width - 116, 0, 102, 30, anchor: AlignRight);
            _open.Click += (_, _) => OpenFile();

            _waveView = new AudioWaveformView { Anchor = Stretch };
            _waveView.SetBounds(14, 38, width - 28, 116);
            _waveView.RangeChanged += SetRange;
            _waveView.MouseDown += (_, _) => { if (_wave != null) _protectSource = true; };
            _waveView.MouseWheel += (_, _) => { if (_wave != null) _protectSource = true; };
            _body.Controls.Add(_waveView);
            _tips.SetToolTip(_waveView, "Wheel to zoom. Shift + wheel or drag the scrollbar to scroll. Drag to select audio or move a marker.");

            _start = MakeTimeField("Start", 14, false);
            _end = MakeTimeField("End", 160, false);
            _duration = MakeTimeField("Duration", 306, true);
            _play = MakeButton(_body, "Play Selection", 14, 215, 126, 32);
            _play.Click += async (_, _) => await PlayAsync();
            _stop = MakeButton(_body, "Stop", 148, 215, 72, 32);
            _stop.Click += async (_, _) => await StopAsync();

            Label formatLabel = MakeLabel("Format", width - 305, 215, 55, 32);
            formatLabel.Anchor = AlignRight;
            _format = new DarkCombo { Items = ["WAV", "MP3"], Text = "Fragment format", AccessibleName = "Fragment format", Anchor = AlignRight };
            _format.SelectedIndex = 0;
            _format.SetBounds(width - 246, 216, 92, 30);
            _body.Controls.Add(_format);
            _save = MakeButton(_body, "Save Fragment", width - 144, 215, 130, 32, green: true, anchor: AlignRight);
            _save.Click += async (_, _) => await ChooseDestinationAsync();

            _status = MakeLabel("Open an audio file to begin.", 14, 248, width - 28, 20);
            _status.AutoEllipsis = true;
            _status.Anchor = Stretch;
            _playTimer = new System.Windows.Forms.Timer { Interval = 35 };
            _playTimer.Tick += (_, _) => ShowPlayhead();
            _player.SelectionChanged += OnPlaybackChanged;
            _player.SelectionFailed += OnPlaybackFailed;
            RefreshControls();
        }

        public event Action<bool> ExpandedChanged;
        public bool Expanded { get; private set; }
        public bool ShuttingDown => _lifetime.IsCancellationRequested;

        private InputBox MakeInput(int x, int y, int width, int height, string name, bool readOnly)
        {
            var input = new InputBox();
            input.SetBounds(x, y, width, height);
            input.Inner.AccessibleName = name;
            input.Inner.ReadOnly = readOnly;
            _body.Controls.Add(input);
            return input;
        }

        private Label MakeLabel(string text, int x, int y, int width, int height)
        {
            var label = new Label { Text = text, ForeColor = Theme.Dim, Font = Theme.Small, TextAlign = ContentAlignment.MiddleLeft };
            label.SetBounds(x, y, width, height);
            _body.Controls.Add(label);
            return label;
        }

        private InputBox MakeTimeField(string name, int x, bool readOnly)
        {
            MakeLabel(name, x, 158, 132, 18);
            InputBox input = MakeInput(x, 176, 132, 29, name, readOnly);
            if (!readOnly)
            {
                _tips.SetToolTip(input.Inner, "Enter seconds or HH:MM:SS.mmm.");
                input.Inner.KeyDown += (_, e) =>
                {
                    if (e.KeyCode != Keys.Enter) return;
                    e.SuppressKeyPress = true;
                    CommitTimes();
                };
                input.Inner.Leave += (_, _) => CommitTimes();
                input.Inner.TextChanged += (_, _) =>
                {
                    if (_wave != null && !_syncingTimes) _protectSource = true;
                };
            }
            return input;
        }

        private static RoundedButton MakeButton(Control parent, string text, int x, int y, int width, int height,
            bool green = false, AnchorStyles anchor = AnchorStyles.Top | AnchorStyles.Left)
        {
            var button = new RoundedButton
            {
                Text = text, Font = green ? Theme.RegularBold : Theme.Regular, Anchor = anchor,
                ButtonStyle = green ? RoundedButton.StyleGreen : RoundedButton.StyleNeutral
            };
            button.SetBounds(x, y, width, height);
            parent.Controls.Add(button);
            return button;
        }

        private void Toggle()
        {
            Expanded = !Expanded;
            Height = Expanded ? ExpandedHeight : CollapsedHeight;
            _body.Visible = Expanded;
            UpdateToggle();
            ExpandedChanged?.Invoke(Expanded);
            if (Expanded) StartLoading();
            else _ = StopAsync();
        }

        private void UpdateToggle()
        {
            _toggle.Glyph = Expanded ? "\uE70E" : "\uE70D";
            _toggle.AccessibleName = Expanded ? "Collapse Audio Trimmer" : "Expand Audio Trimmer";
            _toggle.Text = _toggle.AccessibleName;
            _tips.SetToolTip(_toggle, _toggle.AccessibleName);
        }

        private void OpenFile()
        {
            if (_showingDialog || ShuttingDown) return;
            using var dialog = new OpenFileDialog
            {
                Title = "Open audio file", CheckFileExists = true, CheckPathExists = true, RestoreDirectory = true,
                Filter = "Audio files|*.wav;*.mp3;*.m4a;*.aac;*.flac;*.ogg;*.opus;*.wma;*.aiff;*.aif;*.mka;*.ac3;*.alac;*.webm;*.mp4|All files|*.*"
            };
            string folder = _source == null ? _defaultOpenFolder() : Path.GetDirectoryName(_source);
            dialog.InitialDirectory = Directory.Exists(folder) ? folder : AppPaths.BaseDir;
            _showingDialog = true;
            try
            {
                if (dialog.ShowDialog(FindForm()) == DialogResult.OK)
                    SetSource(dialog.FileName, protect: true);
            }
            finally { _showingDialog = false; }
            OfferPendingDownload();
        }

        public void OfferDownloadedFile(string path)
        {
            if (ShuttingDown || IsCurrentSource(path)) return;
            _pendingDownload = path;
            OfferPendingDownload();
        }

        private bool IsCurrentSource(string path) => string.Equals(_source, path, StringComparison.OrdinalIgnoreCase);

        private void OfferPendingDownload()
        {
            if (_pendingDownload == null || _showingDialog || _saving || ShuttingDown) return;
            string path = _pendingDownload;
            _pendingDownload = null;
            if (IsCurrentSource(path)) return;
            _showingDialog = true;
            try
            {
                if (!_protectSource || DarkDialog.ConfirmTrimSource(FindForm(), Path.GetFileName(path)))
                    SetSource(path, protect: false);
            }
            finally { _showingDialog = false; }
            if (_pendingDownload != null) BeginInvoke(OfferPendingDownload);
        }

        private void SetSource(string path, bool protect)
        {
            if (IsCurrentSource(path) && _wave != null) return;
            _loadCancellation?.Cancel();
            _ = StopAsync();
            _source = path;
            _protectSource = protect;
            _loadStarted = false;
            _wave = null;
            _waveView.SetWaveform(null);
            _path.Inner.Text = path;
            _path.Inner.SelectionStart = _path.Inner.TextLength;
            _path.Inner.ScrollToCaret();
            _tips.SetToolTip(_path.Inner, path);
            _start.Inner.Clear();
            _end.Inner.Clear();
            _duration.Inner.Clear();
            SetStatus("Audio file selected.", Theme.Dim);
            RefreshControls();
            if (Expanded) StartLoading();
        }

        private void StartLoading()
        {
            if (_source == null || _loadStarted || ShuttingDown) return;
            _loadStarted = true;
            _loadCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _loadTask = LoadAsync(_source, _loadTask, _loadCancellation);
        }

        private async Task LoadAsync(string path, Task previous, CancellationTokenSource cancellation)
        {
            CancellationToken token = cancellation.Token;
            SetStatus("Reading audio and building waveform...", Theme.Dim);
            try
            {
                await previous;
                token.ThrowIfCancellationRequested();
                AudioWaveform wave = await Task.Run(() => AudioTrimMedia.LoadWaveformAsync(path, token), token);
                token.ThrowIfCancellationRequested();
                _wave = wave;
                _waveView.SetWaveform(wave);
                ApplyRange(0, wave.Duration);
                SetStatus("Waveform ready.", Theme.GreenText);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    SetStatus("Could not open audio: " + FirstLine(ex.Message), Theme.Red);
                    _loadStarted = false;
                }
            }
            finally
            {
                if (ReferenceEquals(_loadCancellation, cancellation))
                {
                    _loadCancellation = null;
                    RefreshControls();
                }
                cancellation.Dispose();
            }
        }

        private static string FormatTime(double seconds) =>
            TimeSpan.FromMilliseconds(Math.Round(seconds * 1000)).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

        private static bool ParseTime(string text, out double seconds)
        {
            seconds = 0;
            string[] fields = text.Trim().Split(':');
            if (fields.Length is < 1 or > 3) return false;
            if (!double.TryParse(fields[^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double last)
                || !double.IsFinite(last) || last < 0 || (fields.Length > 1 && last >= 60))
                return false;
            seconds = last;
            if (fields.Length > 1)
            {
                if (!int.TryParse(fields[^2], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes)
                    || (fields.Length == 3 && minutes >= 60)) return false;
                seconds += minutes * 60d;
            }
            if (fields.Length == 3)
            {
                if (!int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out int hours)) return false;
                seconds += hours * 3600d;
            }
            return true;
        }

        private bool CommitTimes()
        {
            if (_wave == null) return false;
            if (_start.Inner.Text == FormatTime(_startTime) && _end.Inner.Text == FormatTime(_endTime)) return true;
            if (!ParseTime(_start.Inner.Text, out double start) || !ParseTime(_end.Inner.Text, out double end)
                || end > _wave.Duration + 0.0005 || end <= start || start >= _wave.Duration)
            {
                SetStatus("Enter a valid range within the file. Start must be before End.", Theme.Red);
                return false;
            }
            SetRange(start, Math.Min(end, _wave.Duration));
            _waveView.Reveal(start);
            return true;
        }

        private void SetRange(double start, double end)
        {
            _protectSource = true;
            if (_playing || _startingPlayback) _ = StopAsync();
            ApplyRange(start, end);
            SetStatus("Selection ready.", Theme.Dim);
        }

        private void ApplyRange(double start, double end)
        {
            _startTime = start;
            _endTime = end;
            _syncingTimes = true;
            try
            {
                _start.Inner.Text = FormatTime(start);
                _end.Inner.Text = FormatTime(end);
                _duration.Inner.Text = FormatTime(end - start);
            }
            finally { _syncingTimes = false; }
            _waveView.SetRange(start, end);
        }

        private async Task PlayAsync()
        {
            if (!CommitTimes() || _saving || ShuttingDown) return;
            _protectSource = true;
            _startingPlayback = true;
            _interrupting = false;
            _previewStart = _startTime;
            double start = _startTime;
            double end = _endTime;
            string path = _source;
            SetStatus("Starting selection playback...", Theme.Dim);
            RefreshControls();
            await _player.PlaySelectionAsync(path, () => new AudioTrimMedia.SelectionStream(path, start, end),
                provider => ((AudioTrimMedia.SelectionStream)provider).Interrupt());
            _startingPlayback = false;
            if (!_playing && _status.Text == "Starting selection playback...") SetStatus("Playback stopped.", Theme.Dim);
            if (!IsDisposed) RefreshControls();
        }

        public void MarkPlaybackInterrupted() => _interrupting = true;

        private Task StopAsync()
        {
            MarkPlaybackInterrupted();
            return _player.StopSelectionAsync();
        }

        private void OnPlaybackChanged(bool playing) => OnUiThread(() =>
        {
            _playing = playing;
            _playTimer.Enabled = playing;
            if (playing)
            {
                _waveView.Reveal(_previewStart);
                _waveView.SetPlayhead(_previewStart);
                SetStatus("Playing selection...", Theme.GreenText);
            }
            else
            {
                _waveView.SetPlayhead(null);
                if (_wave != null && !_saving)
                    SetStatus(_interrupting ? "Playback stopped." : "Selection playback finished.", Theme.Dim);
            }
            RefreshControls();
        });

        private void OnPlaybackFailed(Exception error) => OnUiThread(() =>
            SetStatus("Could not play selection: " + FirstLine(error.Message), Theme.Red));

        private void OnUiThread(Action action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(() => { if (!IsDisposed) action(); }); }
                catch (InvalidOperationException) { }
            }
            else action();
        }

        private void ShowPlayhead()
        {
            if (_player.SelectionPosition is double elapsed)
                _waveView.SetPlayhead(Math.Min(_endTime, _previewStart + elapsed));
        }

        private async Task ChooseDestinationAsync()
        {
            if (!CommitTimes() || _saving || _showingDialog || ShuttingDown) return;
            if (!File.Exists(_source))
            {
                SetStatus("The source audio file could not be found.", Theme.Red);
                return;
            }
            bool mp3 = _format.SelectedIndex == 1;
            using var dialog = new SaveFileDialog
            {
                Title = "Save audio fragment", Filter = mp3 ? "MP3 audio|*.mp3" : "WAV audio|*.wav",
                DefaultExt = mp3 ? "mp3" : "wav", AddExtension = true, OverwritePrompt = false, RestoreDirectory = true,
                InitialDirectory = Path.GetDirectoryName(_source), FileName = Path.GetFileNameWithoutExtension(_source) + "_trimmed"
            };
            _showingDialog = true;
            try
            {
                if (dialog.ShowDialog(FindForm()) == DialogResult.OK && !ShuttingDown)
                {
                    string destination = Path.ChangeExtension(dialog.FileName, mp3 ? ".mp3" : ".wav");
                    _protectSource = true;
                    _saveTask = SaveAsync(destination, mp3, _source, _wave, _startTime, _endTime);
                }
            }
            finally { _showingDialog = false; }
            await _saveTask;
            OfferPendingDownload();
        }

        private async Task SaveAsync(string path, bool mp3, string source, AudioWaveform wave, double start, double end)
        {
            _saving = true;
            RefreshControls();
            try
            {
                await StopAsync();
                SetStatus("Saving fragment...", Theme.Dim);
                await AudioTrimMedia.SaveAsync(source, path, wave, start, end, mp3, _lifetime.Token);
                SetStatus("Saved: " + Path.GetFileName(path), Theme.GreenText);
            }
            catch (OperationCanceledException) when (ShuttingDown) { }
            catch (Exception ex)
            {
                SetStatus("Could not save fragment: " + FirstLine(ex.Message), Theme.Red);
            }
            finally
            {
                _saving = false;
                RefreshControls();
            }
        }

        private void RefreshControls()
        {
            bool ready = _wave != null && !_saving && !ShuttingDown;
            _open.Enabled = !_saving && !ShuttingDown;
            _start.Inner.ReadOnly = !ready;
            _end.Inner.ReadOnly = !ready;
            _waveView.Enabled = !_saving;
            _play.Enabled = ready && !_startingPlayback && !_playing;
            _stop.Enabled = _playing || _startingPlayback;
            _format.Enabled = ready;
            _save.Enabled = ready;
        }

        private void SetStatus(string text, Color color)
        {
            _status.Text = text;
            _status.ForeColor = color;
            _tips.SetToolTip(_status, text);
        }

        private static string FirstLine(string message) => message.Split('\n', 2)[0].Trim();

        public Task ShutdownAsync()
        {
            _lifetime.Cancel();
            return Task.WhenAll(_loadTask, _saveTask, StopAsync());
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _player.SelectionChanged -= OnPlaybackChanged;
                _player.SelectionFailed -= OnPlaybackFailed;
                _playTimer.Dispose();
                _tips.Dispose();
                _lifetime.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
