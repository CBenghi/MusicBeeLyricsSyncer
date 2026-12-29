using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace MusicBeePlugin
{
    public sealed class LyricsSyncerPanel : UserControl
    {
        private readonly Plugin.MusicBeeApiInterface _mbApi;
        private readonly LrcHistory _history = new LrcHistory();
        private readonly Dictionary<string, LrcDocument> _drafts = new Dictionary<string, LrcDocument>(StringComparer.OrdinalIgnoreCase);

        private LrcDocument _doc = new LrcDocument();
        private string _currentFileUrl;
        private string _currentTrackDisplay = "No track playing";
        private bool _isDirty;
        private int _lastHighlightedRow = -1;
        private int _currentPosMs;
        private int _currentDurMs;
        private bool _updatingGrid;

        // Loop selection state
        private bool _loopEnabled;
        private int _loopStartMs;
        private int _loopEndMs;

        // UI controls
        private readonly Label _trackLabel;
        private readonly Label _clockLabel;
        private readonly Button _btnPlayPause;
        private readonly CheckBox _chkTapMode;
        private readonly CheckBox _chkAutoFollow;
        private readonly CheckBox _chkLoopSelection;
        private readonly CheckBox _chkShiftAll;
        private readonly NumericUpDown _numReactionOffset;
        private readonly DataGridView _grid;
        private readonly Label _statusLabel;
        private readonly Timer _pollTimer;

        // Theme colors
        private Color _bgColor = Color.FromArgb(30, 30, 30);
        private Color _panelColor = Color.FromArgb(40, 40, 40);
        private Color _fgColor = Color.FromArgb(230, 230, 230);
        private Color _accentColor = Color.FromArgb(55, 110, 175);
        private Color _activeRowColor = Color.FromArgb(44, 72, 56);
        private Color _progressFillColor = Color.FromArgb(62, 130, 88);
        private Color _progressBarColor = Color.FromArgb(88, 196, 128);
        private Color _timedPassedColor = Color.FromArgb(72, 135, 96);
        private Color _timedUpcomingColor = Color.FromArgb(85, 130, 185);
        private Color _borderColor = Color.FromArgb(65, 65, 65);

        public LyricsSyncerPanel(Plugin.MusicBeeApiInterface mbApi)
        {
            _mbApi = mbApi;
            Dock = DockStyle.Fill;
            DoubleBuffered = true;
            LoadSkinColors();

            BackColor = _bgColor;
            ForeColor = _fgColor;
            Font = new Font("Segoe UI", 9f);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 6,
                Padding = new Padding(4),
                BackColor = _bgColor
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 0: Track + Clock + File actions
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 1: Timeline nudge + loop
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 2: Tap-to-sync + offset
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 3: Distribute & Shift utilities
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // 4: Lyrics grid
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 5: Status bar

            // Row 0: Header
            var headerPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 2,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 4)
            };
            headerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            headerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _trackLabel = new Label
            {
                Text = "No track playing",
                AutoEllipsis = true,
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                ForeColor = _fgColor,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _clockLabel = new Label
            {
                Text = "00:00.00 / 00:00.00",
                AutoSize = true,
                Font = new Font("Consolas", 9.5f, FontStyle.Bold),
                ForeColor = _fgColor,
                TextAlign = ContentAlignment.MiddleRight,
                Padding = new Padding(6, 2, 0, 2)
            };

            var fileButtons = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                Margin = new Padding(0, 2, 0, 0)
            };
            fileButtons.Controls.Add(MakeButton("Reload", "Load lyrics from the currently playing track", (s, e) => ReloadFromNowPlayingWithPrompt()));
            fileButtons.Controls.Add(MakeButton("Paste", "Replace editor with plain/LRC lyrics from clipboard", (s, e) => PasteLyricsFromClipboard()));
            fileButtons.Controls.Add(MakeButton("Save Tag", "Save synced LRC to the track's embedded Lyrics tag (Ctrl+S)", (s, e) => SaveToTrackTag(), isPrimary: true));
            fileButtons.Controls.Add(MakeButton("Export .lrc", "Save a sidecar .lrc file next to the audio file", (s, e) => ExportSidecarLrc()));
            fileButtons.Controls.Add(MakeButton("Undo", "Undo last edit (Ctrl+Z)", (s, e) => DoUndo()));
            fileButtons.Controls.Add(MakeButton("Redo", "Redo edit (Ctrl+Y)", (s, e) => DoRedo()));

            headerPanel.Controls.Add(_trackLabel, 0, 0);
            headerPanel.Controls.Add(_clockLabel, 1, 0);
            headerPanel.Controls.Add(fileButtons, 0, 1);
            headerPanel.SetColumnSpan(fileButtons, 2);

            // Row 1: Timeline controls
            var timelineBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                BackColor = _panelColor,
                Padding = new Padding(3),
                Margin = new Padding(0, 0, 0, 4)
            };
            timelineBar.Controls.Add(MakeButton("-5s", "Seek backward 5 seconds", (s, e) => SeekRelative(-5000)));
            timelineBar.Controls.Add(MakeButton("-1s", "Seek backward 1 second (Alt+Left)", (s, e) => SeekRelative(-1000)));
            timelineBar.Controls.Add(MakeButton("-250ms", "Seek backward 250 ms (Ctrl+Alt+Left)", (s, e) => SeekRelative(-250)));
            _btnPlayPause = MakeButton("Play/Pause", "Toggle playback", (s, e) => TogglePlayPause(), isPrimary: true);
            timelineBar.Controls.Add(_btnPlayPause);
            timelineBar.Controls.Add(MakeButton("+250ms", "Seek forward 250 ms (Ctrl+Alt+Right)", (s, e) => SeekRelative(250)));
            timelineBar.Controls.Add(MakeButton("+1s", "Seek forward 1 second (Alt+Right)", (s, e) => SeekRelative(1000)));
            timelineBar.Controls.Add(MakeButton("+5s", "Seek forward 5 seconds", (s, e) => SeekRelative(5000)));
            timelineBar.Controls.Add(MakeButton("Jump -0.5s", "Jump to selected line's timestamp with 0.5s lead-in", (s, e) => JumpToSelectedLine(-500)));

            _chkLoopSelection = new CheckBox
            {
                Text = "Loop selection",
                AutoSize = true,
                ForeColor = _fgColor,
                Margin = new Padding(6, 5, 2, 2)
            };
            _chkLoopSelection.CheckedChanged += (s, e) => UpdateLoopRangeFromSelection(seekToStart: true);
            timelineBar.Controls.Add(_chkLoopSelection);

            // Row 2: Tap-to-sync bar
            var syncBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                BackColor = _panelColor,
                Padding = new Padding(3),
                Margin = new Padding(0, 0, 0, 4)
            };
            syncBar.Controls.Add(MakeButton("Stamp & Next", "Stamp current time on selected line and move to next (Ctrl+Enter, or Space in Tap Mode)", (s, e) => StampSelectedLine(advance: true), isPrimary: true));
            syncBar.Controls.Add(MakeButton("Stamp Only", "Stamp current time without advancing", (s, e) => StampSelectedLine(advance: false)));
            syncBar.Controls.Add(MakeButton("Clear Time", "Remove timestamp from selected line(s)", (s, e) => ClearSelectedTimestamps()));

            var lblOffset = new Label
            {
                Text = "Offset(ms):",
                AutoSize = true,
                ForeColor = _fgColor,
                Margin = new Padding(6, 6, 2, 2)
            };
            _numReactionOffset = new NumericUpDown
            {
                Minimum = -1000,
                Maximum = 1000,
                Increment = 25,
                Value = -150,
                Width = 62,
                BackColor = _bgColor,
                ForeColor = _fgColor,
                Margin = new Padding(0, 3, 4, 2)
            };
            syncBar.Controls.Add(lblOffset);
            syncBar.Controls.Add(_numReactionOffset);

            _chkTapMode = new CheckBox
            {
                Text = "Tap Mode (Space)",
                AutoSize = true,
                ForeColor = _fgColor,
                Margin = new Padding(4, 5, 4, 2)
            };
            syncBar.Controls.Add(_chkTapMode);

            _chkAutoFollow = new CheckBox
            {
                Text = "Follow",
                Checked = true,
                AutoSize = true,
                ForeColor = _fgColor,
                Margin = new Padding(4, 5, 2, 2)
            };
            syncBar.Controls.Add(_chkAutoFollow);

            // Row 3: Distribute & Shift utilities
            var utilBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                BackColor = _panelColor,
                Padding = new Padding(3),
                Margin = new Padding(0, 0, 0, 4)
            };
            utilBar.Controls.Add(MakeButton("Distribute (Length)", "Distribute intermediate timestamps between first & last selected lines proportionally by text length", (s, e) => DistributeSelection(proportional: true)));
            utilBar.Controls.Add(MakeButton("Distribute (Even)", "Distribute intermediate timestamps evenly between first & last selected lines", (s, e) => DistributeSelection(proportional: false)));
            utilBar.Controls.Add(MakeButton("Fill All Gaps", "Interpolate all untimed gaps between timed anchors across the whole song (by length)", (s, e) => FillAllGaps()));
            utilBar.Controls.Add(MakeButton("Shift -250ms", "Shift timestamps earlier by 250ms", (s, e) => ShiftLines(-250)));
            utilBar.Controls.Add(MakeButton("Shift -50ms", "Shift timestamps earlier by 50ms", (s, e) => ShiftLines(-50)));
            utilBar.Controls.Add(MakeButton("Shift +50ms", "Shift timestamps later by 50ms", (s, e) => ShiftLines(50)));
            utilBar.Controls.Add(MakeButton("Shift +250ms", "Shift timestamps later by 250ms", (s, e) => ShiftLines(250)));

            _chkShiftAll = new CheckBox
            {
                Text = "Shift All",
                AutoSize = true,
                ForeColor = _fgColor,
                Margin = new Padding(4, 5, 4, 2)
            };
            utilBar.Controls.Add(_chkShiftAll);

            utilBar.Controls.Add(MakeButton("+Line", "Insert an empty line below selection", (s, e) => InsertLineBelow()));
            utilBar.Controls.Add(MakeButton("-Line", "Delete selected line(s)", (s, e) => DeleteSelectedLines()));

            // Row 4: Lyrics DataGridView
            _grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                RowHeadersVisible = false,
                MultiSelect = true,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                BackgroundColor = _bgColor,
                GridColor = _borderColor,
                BorderStyle = BorderStyle.FixedSingle,
                EnableHeadersVisualStyles = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
            };

            // Enable DoubleBuffered on DataGridView to prevent flicker during live progress painting.
            typeof(DataGridView).InvokeMember(
                "DoubleBuffered",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.SetProperty,
                null,
                _grid,
                new object[] { true });

            _grid.ColumnHeadersDefaultCellStyle.BackColor = _panelColor;
            _grid.ColumnHeadersDefaultCellStyle.ForeColor = _fgColor;
            _grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);

            _grid.DefaultCellStyle.BackColor = _bgColor;
            _grid.DefaultCellStyle.ForeColor = _fgColor;
            _grid.DefaultCellStyle.SelectionBackColor = _accentColor;
            _grid.DefaultCellStyle.SelectionForeColor = Color.White;
            _grid.DefaultCellStyle.Font = new Font("Segoe UI", 9.5f);

            var colIndex = new DataGridViewTextBoxColumn
            {
                Name = "ColIndex",
                HeaderText = "#",
                ReadOnly = true,
                FillWeight = 10,
                MinimumWidth = 30
            };
            var colTime = new DataGridViewTextBoxColumn
            {
                Name = "ColTime",
                HeaderText = "Time",
                FillWeight = 24,
                MinimumWidth = 82
            };
            colTime.DefaultCellStyle.Font = new Font("Consolas", 9f);

            var colText = new DataGridViewTextBoxColumn
            {
                Name = "ColText",
                HeaderText = "Lyrics",
                FillWeight = 66,
                MinimumWidth = 120
            };

            _grid.Columns.AddRange(colIndex, colTime, colText);
            _grid.CellEndEdit += Grid_CellEndEdit;
            _grid.CellDoubleClick += Grid_CellDoubleClick;
            _grid.CellPainting += Grid_CellPainting;
            _grid.SelectionChanged += (s, e) => { if (_chkLoopSelection.Checked && !_updatingGrid) UpdateLoopRangeFromSelection(seekToStart: false); };
            _grid.KeyDown += Grid_KeyDown;

            // Row 5: Status bar
            _statusLabel = new Label
            {
                Text = "Ready. Tip: Enable 'Tap Mode' to stamp lines with Spacebar, or select lines and toggle 'Loop selection'.",
                AutoEllipsis = true,
                Dock = DockStyle.Fill,
                ForeColor = _fgColor,
                BackColor = _panelColor,
                Padding = new Padding(4, 3, 4, 3),
                Margin = new Padding(0, 4, 0, 0)
            };

            root.Controls.Add(headerPanel, 0, 0);
            root.Controls.Add(timelineBar, 0, 1);
            root.Controls.Add(syncBar, 0, 2);
            root.Controls.Add(utilBar, 0, 3);
            root.Controls.Add(_grid, 0, 4);
            root.Controls.Add(_statusLabel, 0, 5);
            Controls.Add(root);

            _pollTimer = new Timer { Interval = 50 };
            _pollTimer.Tick += PollTimer_Tick;
            _pollTimer.Start();

            LoadCurrentTrackLyrics(forceReload: true);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _pollTimer?.Stop();
                _pollTimer?.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.S))
            {
                SaveToTrackTag();
                return true;
            }
            if (keyData == (Keys.Control | Keys.Z) && !_grid.IsCurrentCellInEditMode)
            {
                DoUndo();
                return true;
            }
            if (keyData == (Keys.Control | Keys.Y) && !_grid.IsCurrentCellInEditMode)
            {
                DoRedo();
                return true;
            }
            if (keyData == (Keys.Control | Keys.Enter))
            {
                StampSelectedLine(advance: true);
                return true;
            }
            if (keyData == (Keys.Alt | Keys.Left))
            {
                SeekRelative(-1000);
                return true;
            }
            if (keyData == (Keys.Alt | Keys.Right))
            {
                SeekRelative(1000);
                return true;
            }
            if (keyData == (Keys.Control | Keys.Alt | Keys.Left))
            {
                SeekRelative(-250);
                return true;
            }
            if (keyData == (Keys.Control | Keys.Alt | Keys.Right))
            {
                SeekRelative(250);
                return true;
            }
            if (_chkTapMode.Checked && keyData == Keys.Space && !_grid.IsCurrentCellInEditMode)
            {
                StampSelectedLine(advance: true);
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void LoadSkinColors()
        {
            try
            {
                int bg = _mbApi.Setting_GetSkinElementColour(
                    Plugin.SkinElement.SkinSubPanel,
                    Plugin.ElementState.ElementStateDefault,
                    Plugin.ElementComponent.ComponentBackground);
                int fg = _mbApi.Setting_GetSkinElementColour(
                    Plugin.SkinElement.SkinSubPanel,
                    Plugin.ElementState.ElementStateDefault,
                    Plugin.ElementComponent.ComponentForeground);

                if (bg != 0) _bgColor = Color.FromArgb(255, Color.FromArgb(bg));
                if (fg != 0) _fgColor = Color.FromArgb(255, Color.FromArgb(fg));

                bool isLight = _bgColor.GetBrightness() > 0.5f;
                _panelColor = isLight
                    ? ControlPaint.Dark(_bgColor, 0.06f)
                    : ControlPaint.Light(_bgColor, 0.12f);
                _borderColor = isLight
                    ? ControlPaint.Dark(_bgColor, 0.2f)
                    : ControlPaint.Light(_bgColor, 0.25f);
                _activeRowColor = isLight
                    ? Color.FromArgb(224, 242, 230)
                    : Color.FromArgb(40, 66, 52);
                _progressFillColor = isLight
                    ? Color.FromArgb(182, 228, 198)
                    : Color.FromArgb(56, 112, 78);
                _progressBarColor = isLight
                    ? Color.FromArgb(46, 152, 88)
                    : Color.FromArgb(88, 196, 128);
                _timedPassedColor = isLight
                    ? Color.FromArgb(62, 160, 100)
                    : Color.FromArgb(72, 145, 102);
                _timedUpcomingColor = isLight
                    ? Color.FromArgb(80, 130, 195)
                    : Color.FromArgb(85, 135, 195);
            }
            catch
            {
                // Fall back to default dark palette.
            }
        }

        private Button MakeButton(string text, string tooltip, EventHandler onClick, bool isPrimary = false)
        {
            var btn = new Button
            {
                Text = text,
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                BackColor = isPrimary ? _accentColor : _bgColor,
                ForeColor = isPrimary ? Color.White : _fgColor,
                Padding = new Padding(4, 1, 4, 1),
                Margin = new Padding(2),
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderColor = _borderColor;
            btn.Click += onClick;
            var tip = new ToolTip();
            tip.SetToolTip(btn, tooltip);
            return btn;
        }

        private void MarkDirty()
        {
            _isDirty = true;
            if (!string.IsNullOrEmpty(_currentFileUrl))
            {
                _drafts[_currentFileUrl] = _doc.Clone();
            }
            UpdateTrackLabel();
        }

        private void UpdateTrackLabel()
        {
            _trackLabel.Text = _isDirty ? "* " + _currentTrackDisplay : _currentTrackDisplay;
        }

        public void OnTrackChanged()
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)(() => HandleTrackChanged()));
                return;
            }
            HandleTrackChanged();
        }

        public void OnLyricsReady()
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)(() => HandleLyricsReady()));
                return;
            }
            HandleLyricsReady();
        }

        private void HandleTrackChanged()
        {
            string newUrl = _mbApi.NowPlaying_GetFileUrl();

            // If playback stopped / song ended with no next track, NEVER wipe the editor!
            if (string.IsNullOrEmpty(newUrl))
            {
                if (!string.IsNullOrEmpty(_currentFileUrl))
                {
                    SetStatus("Playback ended — lyrics kept in editor.");
                }
                return;
            }

            // Same track restarted or re-triggered: keep current editor state intact.
            if (string.Equals(newUrl, _currentFileUrl, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Different track started while we have unsaved edits: preserve draft and keep editor on the edited track.
            if (_isDirty && !string.IsNullOrEmpty(_currentFileUrl))
            {
                _drafts[_currentFileUrl] = _doc.Clone();
                _chkLoopSelection.Checked = false;
                SetStatus("Track ended/changed — unsaved edits preserved. Click 'Save Tag' or 'Reload' to switch to the now-playing track.");
                return;
            }

            LoadCurrentTrackLyrics(forceReload: false);
        }

        private void HandleLyricsReady()
        {
            // Only auto-populate when MusicBee finishes downloading lyrics if we're on the same track,
            // haven't edited anything, and the editor is currently empty.
            string newUrl = _mbApi.NowPlaying_GetFileUrl();
            if (!_isDirty &&
                _doc.Lines.Count == 0 &&
                !string.IsNullOrEmpty(newUrl) &&
                string.Equals(newUrl, _currentFileUrl, StringComparison.OrdinalIgnoreCase))
            {
                LoadCurrentTrackLyrics(forceReload: false);
            }
        }

        private void ReloadFromNowPlayingWithPrompt()
        {
            if (_isDirty)
            {
                var res = MessageBox.Show(
                    this,
                    "You have unsaved lyric edits. Discard them and load lyrics from the currently playing track?",
                    "Lyrics Syncer",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (res != DialogResult.Yes)
                {
                    return;
                }
                if (!string.IsNullOrEmpty(_currentFileUrl))
                {
                    _drafts.Remove(_currentFileUrl);
                }
            }

            LoadCurrentTrackLyrics(forceReload: true);
        }

        public void LoadCurrentTrackLyrics(bool forceReload = false)
        {
            try
            {
                string newUrl = _mbApi.NowPlaying_GetFileUrl();
                if (string.IsNullOrEmpty(newUrl))
                {
                    // Do not wipe existing lyrics if playback simply stopped.
                    if (forceReload && string.IsNullOrEmpty(_currentFileUrl))
                    {
                        _currentTrackDisplay = "No track playing";
                        _isDirty = false;
                        UpdateTrackLabel();
                        _doc = new LrcDocument();
                        _history.Clear();
                        RefreshGrid();
                    }
                    else
                    {
                        SetStatus("No track currently playing — keeping editor contents.");
                    }
                    return;
                }

                _currentFileUrl = newUrl;
                string title = _mbApi.NowPlaying_GetFileTag(Plugin.MetaDataType.TrackTitle);
                string artist = _mbApi.NowPlaying_GetFileTag(Plugin.MetaDataType.Artist);

                _currentTrackDisplay = string.IsNullOrWhiteSpace(artist)
                    ? title
                    : $"{artist} — {title}";

                if (!forceReload && _drafts.TryGetValue(_currentFileUrl, out var draft))
                {
                    _doc = draft.Clone();
                    _isDirty = true;
                    _history.Clear();
                    _lastHighlightedRow = -1;
                    _chkLoopSelection.Checked = false;
                    UpdateTrackLabel();
                    RefreshGrid(selectRow: _doc.Lines.Count > 0 ? 0 : -1);
                    SetStatus($"Restored unsaved draft ({_doc.Lines.Count} line(s)).");
                    return;
                }

                string lyrics = _mbApi.NowPlaying_GetLyrics();
                if (string.IsNullOrEmpty(lyrics) && _mbApi.Library_GetLyrics != null)
                {
                    lyrics = _mbApi.Library_GetLyrics(_currentFileUrl, Plugin.LyricsType.NotSpecified);
                }

                _doc = LrcDocument.Parse(lyrics);
                _isDirty = false;
                _history.Clear();
                _lastHighlightedRow = -1;
                _chkLoopSelection.Checked = false;
                UpdateTrackLabel();
                RefreshGrid(selectRow: _doc.Lines.Count > 0 ? 0 : -1);
                SetStatus($"Loaded {_doc.Lines.Count} line(s).");
            }
            catch (Exception ex)
            {
                SetStatus("Error loading lyrics: " + ex.Message);
            }
        }

        private void RefreshGrid(int selectRow = -1)
        {
            _updatingGrid = true;
            try
            {
                int firstDisplayed = _grid.FirstDisplayedScrollingRowIndex;
                _grid.Rows.Clear();
                for (int i = 0; i < _doc.Lines.Count; i++)
                {
                    var line = _doc.Lines[i];
                    _grid.Rows.Add((i + 1).ToString(), line.FormattedTimestamp, line.Text);
                }

                if (selectRow >= 0 && selectRow < _grid.Rows.Count)
                {
                    _grid.ClearSelection();
                    _grid.Rows[selectRow].Selected = true;
                    _grid.CurrentCell = _grid.Rows[selectRow].Cells[1];
                }

                if (firstDisplayed >= 0 && firstDisplayed < _grid.Rows.Count)
                {
                    _grid.FirstDisplayedScrollingRowIndex = firstDisplayed;
                }
            }
            finally
            {
                _updatingGrid = false;
            }

            if (_chkLoopSelection.Checked)
            {
                UpdateLoopRangeFromSelection(seekToStart: false);
            }
        }

        private bool IsEditingNowPlayingTrack()
        {
            if (string.IsNullOrEmpty(_currentFileUrl)) return false;
            string nowUrl = _mbApi.NowPlaying_GetFileUrl();
            return !string.IsNullOrEmpty(nowUrl) &&
                   string.Equals(nowUrl, _currentFileUrl, StringComparison.OrdinalIgnoreCase);
        }

        private void PollTimer_Tick(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(_currentFileUrl)) return;

            try
            {
                var state = _mbApi.Player_GetPlayState();
                _btnPlayPause.Text = state == Plugin.PlayState.Playing ? "Pause" : "Play";

                if (!IsEditingNowPlayingTrack())
                {
                    return;
                }

                int pos = _mbApi.Player_GetPosition();
                int dur = _mbApi.NowPlaying_GetDuration();
                _currentPosMs = pos;
                _currentDurMs = dur;
                _clockLabel.Text = $"{LrcDocument.FormatClock(pos)} / {LrcDocument.FormatClock(dur)}";

                // Loop selection
                if (_loopEnabled && state == Plugin.PlayState.Playing && _loopEndMs > _loopStartMs)
                {
                    if (pos >= _loopEndMs || pos < _loopStartMs - 500)
                    {
                        _mbApi.Player_SetPosition(_loopStartMs);
                        _currentPosMs = _loopStartMs;
                    }
                }

                // Highlight active line & animate its progress bar
                int active = _doc.FindActiveLineIndex(_currentPosMs);
                if (active != _lastHighlightedRow)
                {
                    int oldRow = _lastHighlightedRow;
                    _lastHighlightedRow = active;

                    if (oldRow >= 0 && oldRow < _grid.Rows.Count)
                    {
                        _grid.InvalidateRow(oldRow);
                    }
                    if (active >= 0 && active < _grid.Rows.Count)
                    {
                        _grid.InvalidateRow(active);
                        if (_chkAutoFollow.Checked && !_grid.IsCurrentCellInEditMode && !_chkTapMode.Checked)
                        {
                            int targetFirst = Math.Max(0, active - 3);
                            if (targetFirst < _grid.Rows.Count)
                            {
                                _grid.FirstDisplayedScrollingRowIndex = targetFirst;
                            }
                        }
                    }
                }
                else if (active >= 0 && active < _grid.Rows.Count && state == Plugin.PlayState.Playing)
                {
                    // Repaint active row so the time progress indicator sweeps smoothly.
                    _grid.InvalidateRow(active);
                }
            }
            catch
            {
                // Ignore transient polling errors while tracks change.
            }
        }

        private void Grid_CellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _doc.Lines.Count) return;
            if (e.ColumnIndex != 1 && e.ColumnIndex != 2) return;

            var line = _doc.Lines[e.RowIndex];
            if (!line.TimestampMs.HasValue) return;

            bool isSelected = (e.State & DataGridViewElementStates.Selected) != 0;
            bool isActive = e.RowIndex == _lastHighlightedRow && IsEditingNowPlayingTrack();
            double? progressOpt = IsEditingNowPlayingTrack()
                ? _doc.GetLineProgress(e.RowIndex, _currentPosMs, _currentDurMs)
                : null;
            double progress = progressOpt ?? 0.0;

            e.Handled = true;

            // Base background
            Color baseBg = isSelected
                ? e.CellStyle.SelectionBackColor
                : (isActive ? _activeRowColor : e.CellStyle.BackColor);

            using (var bgBrush = new SolidBrush(baseBg))
            {
                e.Graphics.FillRectangle(bgBrush, e.CellBounds);
            }

            // Progress fill for active timed line
            if (isActive && progress > 0.0)
            {
                int fillWidth = Math.Max(1, (int)Math.Round(e.CellBounds.Width * Math.Min(1.0, progress)));
                var fillRect = new Rectangle(e.CellBounds.Left, e.CellBounds.Top, fillWidth, e.CellBounds.Height);
                Color washColor = isSelected
                    ? Color.FromArgb(90, _progressBarColor)
                    : _progressFillColor;

                using (var washBrush = new SolidBrush(washColor))
                {
                    e.Graphics.FillRectangle(washBrush, fillRect);
                }

                // Crisp progress strip along the bottom edge of the active row
                var barRect = new Rectangle(e.CellBounds.Left, e.CellBounds.Bottom - 3, fillWidth, 3);
                using (var barBrush = new SolidBrush(_progressBarColor))
                {
                    e.Graphics.FillRectangle(barBrush, barRect);
                }
            }

            // Left status bar on the Time column for all timed lines (passed vs active vs upcoming)
            if (e.ColumnIndex == 1)
            {
                Color stripColor = isActive
                    ? _progressBarColor
                    : (progress >= 1.0 ? _timedPassedColor : _timedUpcomingColor);
                var stripRect = new Rectangle(e.CellBounds.Left, e.CellBounds.Top + 1, 3, Math.Max(1, e.CellBounds.Height - 2));
                using (var stripBrush = new SolidBrush(stripColor))
                {
                    e.Graphics.FillRectangle(stripBrush, stripRect);
                }

                // Subtle bottom bar on already-passed timed lines in the Time column
                if (!isActive && progress >= 1.0)
                {
                    var passedRect = new Rectangle(e.CellBounds.Left + 3, e.CellBounds.Bottom - 2, Math.Max(0, e.CellBounds.Width - 3), 2);
                    using (var passedBrush = new SolidBrush(_timedPassedColor))
                    {
                        e.Graphics.FillRectangle(passedBrush, passedRect);
                    }
                }
            }

            // Paint cell border & text
            e.Paint(e.ClipBounds, DataGridViewPaintParts.Border | DataGridViewPaintParts.ContentForeground);
        }

        private void SeekRelative(int deltaMs)
        {
            int pos = _mbApi.Player_GetPosition();
            int dur = _mbApi.NowPlaying_GetDuration();
            int target = Math.Max(0, pos + deltaMs);
            if (dur > 0) target = Math.Min(dur - 50, target);
            _mbApi.Player_SetPosition(target);
            SetStatus($"Seeked to {LrcDocument.FormatClock(target)}");
        }

        private void TogglePlayPause()
        {
            _mbApi.Player_PlayPause();
        }

        private void JumpToSelectedLine(int leadInMs)
        {
            int row = GetPrimarySelectedRow();
            if (row < 0 || row >= _doc.Lines.Count) return;
            var ts = _doc.Lines[row].TimestampMs;
            if (!ts.HasValue)
            {
                SetStatus("Selected line does not have a timestamp yet.");
                return;
            }
            int target = Math.Max(0, ts.Value + leadInMs);
            _mbApi.Player_SetPosition(target);
            SetStatus($"Jumped to line {row + 1} ({LrcDocument.FormatClock(target)}).");
        }

        private void UpdateLoopRangeFromSelection(bool seekToStart)
        {
            if (!_chkLoopSelection.Checked)
            {
                _loopEnabled = false;
                SetStatus("Loop selection disabled.");
                return;
            }

            var indices = GetSelectedRowIndices();
            int dur = _mbApi.NowPlaying_GetDuration();
            var range = _doc.GetSelectionLoopRange(indices, dur);
            if (range == null)
            {
                _loopEnabled = false;
                _chkLoopSelection.Checked = false;
                SetStatus("Loop selection requires at least one timed line in the selection.");
                return;
            }

            _loopStartMs = range.Item1;
            _loopEndMs = range.Item2;
            _loopEnabled = _loopEndMs > _loopStartMs;

            if (_loopEnabled)
            {
                if (seekToStart)
                {
                    _mbApi.Player_SetPosition(_loopStartMs);
                }
                string label = indices.Count > 1
                    ? $"lines {indices[0] + 1}–{indices[indices.Count - 1] + 1}"
                    : $"line {indices[0] + 1}";
                SetStatus($"Looping selection ({label}): {LrcDocument.FormatClock(_loopStartMs)} – {LrcDocument.FormatClock(_loopEndMs)}.");
            }
        }

        private void StampSelectedLine(bool advance)
        {
            int row = GetPrimarySelectedRow();
            if (row < 0 || row >= _doc.Lines.Count) return;

            int pos = _mbApi.Player_GetPosition();
            int offset = (int)_numReactionOffset.Value;

            _history.PushSnapshot(_doc);
            _doc.StampLine(row, pos, offset);
            MarkDirty();

            _updatingGrid = true;
            _grid.Rows[row].Cells[1].Value = _doc.Lines[row].FormattedTimestamp;
            _updatingGrid = false;

            int nextRow = advance && row + 1 < _doc.Lines.Count ? row + 1 : row;
            _grid.ClearSelection();
            _grid.Rows[nextRow].Selected = true;
            _grid.CurrentCell = _grid.Rows[nextRow].Cells[1];
            _grid.InvalidateRow(row);

            if (_chkLoopSelection.Checked)
            {
                UpdateLoopRangeFromSelection(seekToStart: false);
            }

            SetStatus($"Stamped line {row + 1} at {_doc.Lines[row].FormattedTimestamp}.");
        }

        private void ClearSelectedTimestamps()
        {
            var indices = GetSelectedRowIndices();
            if (indices.Count == 0) return;

            _history.PushSnapshot(_doc);
            foreach (int i in indices)
            {
                _doc.ClearTimestamp(i);
            }
            MarkDirty();
            RefreshGrid(indices[0]);
            SetStatus($"Cleared timestamps on {indices.Count} line(s).");
        }

        private void DistributeSelection(bool proportional)
        {
            var indices = GetSelectedRowIndices();
            if (indices.Count < 3)
            {
                SetStatus("Select at least 3 lines where the first and last lines have timestamps.");
                return;
            }

            int start = indices[0];
            int end = indices[indices.Count - 1];
            if (!_doc.Lines[start].TimestampMs.HasValue || !_doc.Lines[end].TimestampMs.HasValue)
            {
                SetStatus("Both the first and last selected lines must have timestamps to act as anchors.");
                return;
            }

            _history.PushSnapshot(_doc);
            int count = _doc.DistributeIntermediate(start, end, proportional);
            MarkDirty();
            RefreshGrid(start);
            SetStatus($"Distributed {count} intermediate line(s) ({(proportional ? "by length" : "evenly")}).");
        }

        private void FillAllGaps()
        {
            _history.PushSnapshot(_doc);
            int count = _doc.DistributeAllGaps(proportionalByLength: true);
            if (count == 0)
            {
                _doc = _history.Undo(_doc);
                SetStatus("No untimed gaps found between anchored timestamps.");
                return;
            }
            MarkDirty();
            RefreshGrid(GetPrimarySelectedRow());
            SetStatus($"Interpolated {count} untimed line(s) across all gaps.");
        }

        private void ShiftLines(int deltaMs)
        {
            if (_doc.Lines.Count == 0) return;
            int start, end;
            if (_chkShiftAll.Checked)
            {
                start = 0;
                end = _doc.Lines.Count - 1;
            }
            else
            {
                var indices = GetSelectedRowIndices();
                if (indices.Count == 0) return;
                start = indices[0];
                end = indices[indices.Count - 1];
            }

            _history.PushSnapshot(_doc);
            int count = _doc.ShiftTimestamps(start, end, deltaMs);
            MarkDirty();
            RefreshGrid(start);
            string sign = deltaMs >= 0 ? "+" : "";
            SetStatus($"Shifted {count} line(s) by {sign}{deltaMs}ms.");
        }

        private void InsertLineBelow()
        {
            int row = GetPrimarySelectedRow();
            int insertAt = row >= 0 ? row + 1 : _doc.Lines.Count;
            _history.PushSnapshot(_doc);
            _doc.Lines.Insert(insertAt, new LrcLine(null, string.Empty));
            MarkDirty();
            RefreshGrid(insertAt);
            SetStatus($"Inserted blank line at #{insertAt + 1}.");
        }

        private void DeleteSelectedLines()
        {
            var indices = GetSelectedRowIndices();
            if (indices.Count == 0) return;

            _history.PushSnapshot(_doc);
            for (int i = indices.Count - 1; i >= 0; i--)
            {
                _doc.Lines.RemoveAt(indices[i]);
            }
            MarkDirty();
            int selectRow = Math.Min(indices[0], _doc.Lines.Count - 1);
            RefreshGrid(selectRow);
            SetStatus($"Deleted {indices.Count} line(s).");
        }

        private void PasteLyricsFromClipboard()
        {
            if (!Clipboard.ContainsText())
            {
                SetStatus("Clipboard does not contain text.");
                return;
            }
            _history.PushSnapshot(_doc);
            _doc = LrcDocument.Parse(Clipboard.GetText());
            MarkDirty();
            RefreshGrid(_doc.Lines.Count > 0 ? 0 : -1);
            SetStatus($"Loaded {_doc.Lines.Count} line(s) from clipboard.");
        }

        private void SaveToTrackTag()
        {
            if (string.IsNullOrEmpty(_currentFileUrl))
            {
                SetStatus("No active track to save to.");
                return;
            }

            try
            {
                string lrc = _doc.Serialize();
                bool ok = _mbApi.Library_SetFileTag(_currentFileUrl, Plugin.MetaDataType.Lyrics, lrc);
                if (ok)
                {
                    _mbApi.Library_CommitTagsToFile(_currentFileUrl);
                    _mbApi.MB_RefreshPanels();
                    _isDirty = false;
                    _drafts.Remove(_currentFileUrl);
                    UpdateTrackLabel();
                    SetStatus("Saved synced lyrics to track tag.");
                }
                else
                {
                    SetStatus("MusicBee could not write the Lyrics tag for this file.");
                }
            }
            catch (Exception ex)
            {
                SetStatus("Save failed: " + ex.Message);
            }
        }

        private void ExportSidecarLrc()
        {
            if (string.IsNullOrEmpty(_currentFileUrl) || !File.Exists(_currentFileUrl))
            {
                SetStatus("Current track is not a local file.");
                return;
            }

            try
            {
                string lrcPath = Path.ChangeExtension(_currentFileUrl, ".lrc");
                File.WriteAllText(lrcPath, _doc.Serialize(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                SetStatus($"Exported {Path.GetFileName(lrcPath)}.");
            }
            catch (Exception ex)
            {
                SetStatus("Export failed: " + ex.Message);
            }
        }

        private void DoUndo()
        {
            if (!_history.CanUndo) return;
            _doc = _history.Undo(_doc);
            MarkDirty();
            RefreshGrid(GetPrimarySelectedRow());
            SetStatus("Undone.");
        }

        private void DoRedo()
        {
            if (!_history.CanRedo) return;
            _doc = _history.Redo(_doc);
            MarkDirty();
            RefreshGrid(GetPrimarySelectedRow());
            SetStatus("Redone.");
        }

        private void Grid_CellEndEdit(object sender, DataGridViewCellEventArgs e)
        {
            if (_updatingGrid || e.RowIndex < 0 || e.RowIndex >= _doc.Lines.Count) return;

            string rawVal = Convert.ToString(_grid.Rows[e.RowIndex].Cells[e.ColumnIndex].Value) ?? string.Empty;
            if (e.ColumnIndex == 1)
            {
                _history.PushSnapshot(_doc);
                if (string.IsNullOrWhiteSpace(rawVal))
                {
                    _doc.Lines[e.RowIndex].TimestampMs = null;
                    MarkDirty();
                }
                else
                {
                    int? parsed = LrcDocument.TryParseTimestamp(rawVal);
                    if (parsed.HasValue)
                    {
                        _doc.Lines[e.RowIndex].TimestampMs = parsed.Value;
                        _grid.Rows[e.RowIndex].Cells[1].Value = _doc.Lines[e.RowIndex].FormattedTimestamp;
                        MarkDirty();
                    }
                    else
                    {
                        // Revert invalid timestamp input
                        _grid.Rows[e.RowIndex].Cells[1].Value = _doc.Lines[e.RowIndex].FormattedTimestamp;
                        SetStatus("Invalid timestamp format. Use mm:ss.xx (e.g., 01:23.45).");
                    }
                }
                _grid.InvalidateRow(e.RowIndex);
            }
            else if (e.ColumnIndex == 2)
            {
                _history.PushSnapshot(_doc);
                _doc.Lines[e.RowIndex].Text = rawVal;
                MarkDirty();
            }
        }

        private void Grid_CellDoubleClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _doc.Lines.Count) return;
            if (e.ColumnIndex == 0 || e.ColumnIndex == 1)
            {
                JumpToSelectedLine(0);
            }
        }

        private void Grid_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete && !_grid.IsCurrentCellInEditMode)
            {
                ClearSelectedTimestamps();
                e.Handled = true;
            }
        }

        private int GetPrimarySelectedRow()
        {
            if (_grid.CurrentRow != null && _grid.CurrentRow.Index >= 0)
            {
                return _grid.CurrentRow.Index;
            }
            if (_grid.SelectedRows.Count > 0)
            {
                return _grid.SelectedRows[0].Index;
            }
            return -1;
        }

        private List<int> GetSelectedRowIndices()
        {
            var result = new List<int>();
            foreach (DataGridViewRow r in _grid.SelectedRows)
            {
                if (r.Index >= 0 && r.Index < _doc.Lines.Count)
                {
                    result.Add(r.Index);
                }
            }
            if (result.Count == 0)
            {
                int primary = GetPrimarySelectedRow();
                if (primary >= 0) result.Add(primary);
            }
            result.Sort();
            return result;
        }

        private void SetStatus(string message)
        {
            _statusLabel.Text = message;
        }
    }
}
