using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MusicBeePlugin
{
    public sealed class LyricsSyncerPanel : UserControl
    {
        private const int ColIndexIdx = 0;
        private const int ColTimeIdx = 1;
        private const int ColShiftBackCoarseIdx = 2;
        private const int ColShiftBackFineIdx = 3;
        private const int ColShiftFwdFineIdx = 4;
        private const int ColShiftFwdCoarseIdx = 5;
        private const int ColTextIdx = 6;
        private const int ToolbarControlHeight = 26;

        private static readonly HttpClient SharedHttpClient = CreateHttpClient();

        private readonly Plugin.MusicBeeApiInterface _mbApi;
        private readonly LrcHistory _history = new LrcHistory();
        private readonly Dictionary<string, LrcDocument> _drafts = new Dictionary<string, LrcDocument>(StringComparer.OrdinalIgnoreCase);

        private LrcDocument _doc = new LrcDocument();
        private string _currentFileUrl;
        private string _currentTrackDisplay = "No track playing";
        private bool _isDirty;
        private bool _isEditMode = true;
        private int _lastHighlightedRow = -1;
        private int _currentPosMs;
        private int _currentDurMs;
        private int? _pendingSeekMs;
        private int _pendingSeekAttempts;
        private bool _updatingGrid;
        private List<int> _pendingMultiShiftSelection;
        private int _deselectDisplayRowIndex = -1;

        // Beat detection, waveform analysis & Whisper word cache
        private AudioAnalysisData _audioAnalysis;
        private string _audioAnalysisFileUrl;
        private BeatTrackResult _beats = BeatTrackResult.Empty;
        private string _beatsFileUrl;
        private List<TimedWord> _cachedWhisperWords;
        private string _cachedWhisperFileUrl;
        private string _cachedWhisperModel;
        private bool _cachedWhisperIsFullSong;
        private CancellationTokenSource _beatCts;
        private Process _activeWorkerProcess;

        // Loop selection state
        private bool _loopEnabled;
        private int _loopStartMs;
        private int _loopEndMs;

        // UI controls
        private readonly ToolTip _toolTip;
        private readonly Label _trackLabel;
        private readonly Label _clockLabel;
        private readonly Button _btnModeToggle;
        private readonly Button _btnSave;
        private readonly FlowLayoutPanel _fileButtons;
        private readonly FlowLayoutPanel _timelineBar;
        private readonly FlowLayoutPanel _syncBar;
        private readonly TableLayoutPanel _bottomBar;
        private readonly ContextMenuStrip _fetchMenu;
        private readonly ContextMenuStrip _autoSyncMenu;
        private readonly Button _btnPlayPause;
        private readonly CheckBox _chkTapMode;
        private readonly CheckBox _chkAutoFollow;
        private readonly CheckBox _chkShowBeats;
        private readonly CheckBox _chkLoopSelection;
        private readonly NumericUpDown _numReactionOffset;
        private readonly DataGridView _grid;
        private readonly Label _statusLabel;
        private readonly ProgressBar _beatProgressBar;
        private readonly System.Windows.Forms.Timer _pollTimer;
        private readonly Font _editGridFont = new Font("Segoe UI", 9.5f);
        private readonly Font _displayGridFont = new Font("Segoe UI", 10.5f);
        private readonly Font _durationBadgeFont = new Font("Consolas", 8f);
        private readonly Font _autoTimeFont = new Font("Consolas", 9f, FontStyle.Italic);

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
        private Color _autoTimedColor = Color.FromArgb(205, 135, 35);
        private Color _borderColor = Color.FromArgb(65, 65, 65);

        public LyricsSyncerPanel(Plugin.MusicBeeApiInterface mbApi)
        {
            _mbApi = mbApi;
            _toolTip = new ToolTip();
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
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // 0: Track + Clock + Mode toggle
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // 1: Compact file/edit actions
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // 2: Timeline controls + Loop selection
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // 3: Sync & Distribute toolbar
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // 4: Lyrics grid (with inline shift buttons)
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // 5: Bottom bar (Status + Save button)

            // Row 0: Header
            var headerPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 1,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 0, 0, 3)
            };
            headerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            headerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            headerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            headerPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _trackLabel = new Label
            {
                Text = "No track playing",
                AutoEllipsis = true,
                Dock = DockStyle.Fill,
                MinimumSize = new Size(0, ToolbarControlHeight),
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                ForeColor = _fgColor,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0, 2, 4, 2)
            };

            _clockLabel = new Label
            {
                Text = "00:00.00 / 00:00.00",
                AutoSize = true,
                MinimumSize = new Size(0, ToolbarControlHeight),
                Font = new Font("Consolas", 9.5f, FontStyle.Bold),
                ForeColor = _fgColor,
                TextAlign = ContentAlignment.MiddleRight,
                Margin = new Padding(4, 2, 6, 2)
            };

            _btnModeToggle = MakeButton("Display", "Switch between Edit mode and clean Display mode", (s, e) => SetEditMode(!_isEditMode));
            _btnModeToggle.Margin = new Padding(0, 2, 0, 2);

            _fetchMenu = new ContextMenuStrip();
            _fetchMenu.Items.Add("Get MusicBee Downloaded Lyrics", null, (s, e) => FetchFromMusicBeeDownloaded());
            _fetchMenu.Items.Add("Fetch from LRCLIB (Synced / Plain)", null, async (s, e) => await FetchFromLrclibAsync());
            _fetchMenu.Items.Add("Search on Google (Browser)", null, (s, e) => OpenGoogleLyricsSearch());

            _fileButtons = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                BackColor = _panelColor,
                Padding = new Padding(2),
                Margin = new Padding(0, 0, 0, 3)
            };
            _fileButtons.Controls.Add(MakeIconButton("↻", "Reload lyrics from currently playing track", (s, e) => ReloadFromNowPlayingWithPrompt()));
            var btnFetch = MakeButton("Fetch ▾", "Retrieve lyrics (MusicBee downloaded, LRCLIB, or Google search)", (s, e) =>
            {
                var ctrl = (Control)s;
                _fetchMenu.Show(ctrl, new Point(0, ctrl.Height));
            });
            _fileButtons.Controls.Add(btnFetch);
            _fileButtons.Controls.Add(MakeButton("Paste", "Paste lyrics from clipboard (auto-converts Google HTML lyrics)", (s, e) => PasteLyricsFromClipboard()));
            _fileButtons.Controls.Add(MakeButton(".lrc", "Export sidecar .lrc file next to audio file", (s, e) => ExportSidecarLrc()));
            _fileButtons.Controls.Add(MakeIconButton("↩", "Undo last edit (Ctrl+Z)", (s, e) => DoUndo()));
            _fileButtons.Controls.Add(MakeIconButton("↪", "Redo edit (Ctrl+Y)", (s, e) => DoRedo()));
            _fileButtons.Controls.Add(MakeIconButton("+", "Insert blank line below selection", (s, e) => InsertLineBelow()));
            _fileButtons.Controls.Add(MakeIconButton("−", "Delete selected line(s)", (s, e) => DeleteSelectedLines()));

            headerPanel.Controls.Add(_trackLabel, 0, 0);
            headerPanel.Controls.Add(_clockLabel, 1, 0);
            headerPanel.Controls.Add(_btnModeToggle, 2, 0);

            // Row 1: Timeline controls
            _timelineBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                BackColor = _panelColor,
                Padding = new Padding(2),
                Margin = new Padding(0, 0, 0, 3)
            };
            _timelineBar.Controls.Add(MakeIconButton("⏮", "Seek backward 5s", (s, e) => SeekRelative(-5000)));
            _timelineBar.Controls.Add(MakeIconButton("⏪", "Seek backward 1s (Alt+Left)", (s, e) => SeekRelative(-1000)));
            _timelineBar.Controls.Add(MakeIconButton("‹", "Seek backward 250ms (Ctrl+Alt+Left)", (s, e) => SeekRelative(-250)));
            _btnPlayPause = MakeIconButton("▶", "Play / Pause", (s, e) => TogglePlayPause(), isPrimary: true);
            _timelineBar.Controls.Add(_btnPlayPause);
            _timelineBar.Controls.Add(MakeIconButton("›", "Seek forward 250ms (Ctrl+Alt+Right)", (s, e) => SeekRelative(250)));
            _timelineBar.Controls.Add(MakeIconButton("⏩", "Seek forward 1s (Alt+Right)", (s, e) => SeekRelative(1000)));
            _timelineBar.Controls.Add(MakeIconButton("⏭", "Seek forward 5s", (s, e) => SeekRelative(5000)));
            _timelineBar.Controls.Add(MakeButton("⌖ -0.5s", "Jump to selected line with 0.5s lead-in", (s, e) => JumpToSelectedLine(-500)));

            _chkLoopSelection = new CheckBox
            {
                Text = "Loop selection",
                AutoSize = true,
                MinimumSize = new Size(0, ToolbarControlHeight),
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = _fgColor,
                Margin = new Padding(6, 2, 4, 2)
            };
            _chkLoopSelection.CheckedChanged += (s, e) => UpdateLoopRangeFromSelection(seekToStart: true);
            _timelineBar.Controls.Add(_chkLoopSelection);

            // Row 2: Sync & Distribute toolbar
            _syncBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                BackColor = _panelColor,
                Padding = new Padding(2),
                Margin = new Padding(0, 0, 0, 3)
            };
            _syncBar.Controls.Add(MakeButton("● Stamp", "Stamp current time & move to next line (Space in Tap Mode, or Ctrl+Enter)", (s, e) => StampSelectedLine(advance: true), isPrimary: true));
            _syncBar.Controls.Add(MakeIconButton("✕", "Clear timestamp on selected line(s) (Delete)", (s, e) => ClearSelectedTimestamps()));

            var lblOffset = new Label
            {
                Text = "Δms:",
                AutoSize = true,
                MinimumSize = new Size(0, ToolbarControlHeight),
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = _fgColor,
                Margin = new Padding(6, 2, 2, 2)
            };
            _toolTip.SetToolTip(lblOffset, "Reaction-time offset in milliseconds applied when stamping");

            _numReactionOffset = new NumericUpDown
            {
                Minimum = -1000,
                Maximum = 1000,
                Increment = 25,
                Value = -150,
                Width = 58,
                BackColor = _bgColor,
                ForeColor = _fgColor,
                Margin = new Padding(0, 4, 4, 2)
            };
            _toolTip.SetToolTip(_numReactionOffset, "Reaction-time offset in milliseconds applied when stamping");
            _syncBar.Controls.Add(lblOffset);
            _syncBar.Controls.Add(_numReactionOffset);

            _chkTapMode = new CheckBox
            {
                Text = "Tap (Space)",
                Checked = true, // Default ON
                AutoSize = true,
                MinimumSize = new Size(0, ToolbarControlHeight),
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = _fgColor,
                Margin = new Padding(4, 2, 4, 2)
            };
            _toolTip.SetToolTip(_chkTapMode, "Press Spacebar to stamp the current line and advance");
            _syncBar.Controls.Add(_chkTapMode);

            _chkAutoFollow = new CheckBox
            {
                Text = "Follow",
                Checked = true,
                AutoSize = true,
                MinimumSize = new Size(0, ToolbarControlHeight),
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = _fgColor,
                Margin = new Padding(2, 2, 4, 2)
            };
            _syncBar.Controls.Add(_chkAutoFollow);

            _chkShowBeats = new CheckBox
            {
                Text = "Beats",
                Checked = false, // Off by default
                AutoSize = true,
                MinimumSize = new Size(0, ToolbarControlHeight),
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = _fgColor,
                Margin = new Padding(2, 2, 6, 2)
            };
            _toolTip.SetToolTip(_chkShowBeats, "Show detected beat markers as vertical bars behind timed lyrics");
            _chkShowBeats.CheckedChanged += (s, e) => OnShowBeatsChanged();
            _syncBar.Controls.Add(_chkShowBeats);

            _autoSyncMenu = new ContextMenuStrip();
            _autoSyncMenu.Items.Add("AI Sync — Whisper Base (accurate, ~35s)", null, (s, e) => StartWhisperAutoSync("base"));
            _autoSyncMenu.Items.Add("AI Sync — Whisper Tiny (faster, ~15s)", null, (s, e) => StartWhisperAutoSync("tiny"));
            _autoSyncMenu.Items.Add(new ToolStripSeparator());
            _autoSyncMenu.Items.Add("Fast Waveform Sync (~2s)", null, (s, e) => StartWaveformAutoSync());

            _syncBar.Controls.Add(MakeButton("⇿ Len", "Distribute intermediate timestamps between first & last selected lines proportionally by text length", (s, e) => DistributeSelection(proportional: true)));
            _syncBar.Controls.Add(MakeButton("⇿ Even", "Distribute intermediate timestamps evenly between first & last selected lines", (s, e) => DistributeSelection(proportional: false)));
            _syncBar.Controls.Add(MakeButton("⇿ Gaps", "Interpolate all untimed gaps between timed anchors across the whole song", (s, e) => FillAllGaps()));
            _syncBar.Controls.Add(MakeButton("⚡ Auto ▾", "Auto-sync untimed lines using local Whisper AI or fast waveform analysis (preserves confirmed anchors; Ctrl+Z to undo)", (s, e) =>
            {
                var ctrl = (Control)s;
                _autoSyncMenu.Show(ctrl, new Point(0, ctrl.Height));
            }));
            _syncBar.Controls.Add(MakeButton("✕ Auto", "Clear all unconfirmed auto-synced timestamps (keeps confirmed anchors; Ctrl+Z to undo)", (s, e) => ClearAutoTimings()));

            // Row 3: Lyrics DataGridView
            _grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                RowHeadersVisible = false,
                MultiSelect = true,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                EditMode = DataGridViewEditMode.EditOnF2,
                BackgroundColor = _bgColor,
                GridColor = _borderColor,
                BorderStyle = BorderStyle.FixedSingle,
                EnableHeadersVisualStyles = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
            };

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
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Width = 30
            };
            var colTime = new DataGridViewTextBoxColumn
            {
                Name = "ColTime",
                HeaderText = "Time",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Width = 82
            };
            colTime.DefaultCellStyle.Font = new Font("Consolas", 9f);

            var colBackCoarse = MakeInlineShiftColumn("ColShiftBackCoarse", "«", "Shift -250ms (acts on all selected lines)");
            var colBackFine = MakeInlineShiftColumn("ColShiftBackFine", "‹", "Shift -50ms (acts on all selected lines)");
            var colFwdFine = MakeInlineShiftColumn("ColShiftFwdFine", "›", "Shift +50ms (acts on all selected lines)");
            var colFwdCoarse = MakeInlineShiftColumn("ColShiftFwdCoarse", "»", "Shift +250ms (acts on all selected lines)");

            var colText = new DataGridViewTextBoxColumn
            {
                Name = "ColText",
                HeaderText = "Lyrics (double-click to jump, F2 to edit)",
                FillWeight = 100,
                MinimumWidth = 100
            };

            _grid.Columns.AddRange(colIndex, colTime, colBackCoarse, colBackFine, colFwdFine, colFwdCoarse, colText);
            _grid.CellEndEdit += Grid_CellEndEdit;
            _grid.CellDoubleClick += Grid_CellDoubleClick;
            _grid.CellPainting += Grid_CellPainting;
            _grid.CellMouseDown += Grid_CellMouseDown;
            _grid.CellClick += Grid_CellClick;
            _grid.CellContentClick += Grid_CellContentClick;
            _grid.SelectionChanged += Grid_SelectionChanged;
            _grid.KeyDown += Grid_KeyDown;

            // Row 4: Bottom bar (Status + Progress + Save button)
            _bottomBar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 1,
                AutoSize = true,
                Margin = new Padding(0, 4, 0, 0),
                BackColor = _panelColor
            };
            _bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            _bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _statusLabel = new Label
            {
                Text = "Ready. Tap Mode is ON (Space to stamp). Double-click any line to jump.",
                AutoEllipsis = true,
                Dock = DockStyle.Fill,
                ForeColor = _fgColor,
                BackColor = _panelColor,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(4, 3, 4, 3)
            };

            _beatProgressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Width = 90,
                Height = 14,
                Visible = false,
                Style = ProgressBarStyle.Continuous,
                Margin = new Padding(4, 8, 4, 4)
            };

            _btnSave = MakeButton("Save", "Save synced LRC to the track's embedded Lyrics tag (Ctrl+S)", (s, e) => SaveToTrackTag(), isPrimary: false);
            _btnSave.Padding = new Padding(10, 0, 10, 0);
            _btnSave.Margin = new Padding(4, 2, 3, 2);

            _bottomBar.Controls.Add(_statusLabel, 0, 0);
            _bottomBar.Controls.Add(_beatProgressBar, 1, 0);
            _bottomBar.Controls.Add(_btnSave, 2, 0);

            root.Controls.Add(headerPanel, 0, 0);
            root.Controls.Add(_fileButtons, 0, 1);
            root.Controls.Add(_timelineBar, 0, 2);
            root.Controls.Add(_syncBar, 0, 3);
            root.Controls.Add(_grid, 0, 4);
            root.Controls.Add(_bottomBar, 0, 5);
            Controls.Add(root);

            _pollTimer = new System.Windows.Forms.Timer { Interval = 50 };
            _pollTimer.Tick += PollTimer_Tick;
            _pollTimer.Start();

            LoadCurrentTrackLyrics(forceReload: true);
        }

        private DataGridViewButtonColumn MakeInlineShiftColumn(string name, string symbol, string tooltip)
        {
            var col = new DataGridViewButtonColumn
            {
                Name = name,
                HeaderText = symbol,
                Text = symbol,
                UseColumnTextForButtonValue = true,
                FlatStyle = FlatStyle.Flat,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                Width = 22,
                ToolTipText = tooltip
            };
            col.DefaultCellStyle.BackColor = _bgColor;
            col.DefaultCellStyle.ForeColor = BlendColor(_fgColor, _bgColor, 0.45);
            col.DefaultCellStyle.SelectionBackColor = _accentColor;
            col.DefaultCellStyle.SelectionForeColor = Color.White;
            col.DefaultCellStyle.Padding = new Padding(0);
            col.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            return col;
        }

        private static bool IsShiftColumn(int columnIndex)
        {
            return columnIndex >= ColShiftBackCoarseIdx && columnIndex <= ColShiftFwdCoarseIdx;
        }

        private static HttpClient CreateHttpClient()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MusicBeeLyricsSyncer/1.0 (+https://github.com/CBenghi/MusicBeeLyricsSyncer)");
            return client;
        }

        private void SetEditMode(bool editMode)
        {
            _isEditMode = editMode;
            _btnModeToggle.Text = _isEditMode ? "Display" : "Edit";
            _toolTip.SetToolTip(_btnModeToggle, _isEditMode
                ? "Switch to clean Display mode"
                : "Switch to Edit / Sync mode");

            _fileButtons.Visible = _isEditMode;
            _timelineBar.Visible = _isEditMode;
            _syncBar.Visible = _isEditMode;
            _bottomBar.Visible = _isEditMode;

            if (!_isEditMode && _grid.CurrentRow != null && _grid.CurrentRow.Index >= 0 && _grid.Rows.Count > 0)
            {
                _grid.CurrentCell = _grid.Rows[_grid.CurrentRow.Index].Cells[ColTextIdx];
            }

            _grid.Columns[ColIndexIdx].Visible = _isEditMode;
            _grid.Columns[ColTimeIdx].Visible = _isEditMode;
            _grid.Columns[ColShiftBackCoarseIdx].Visible = _isEditMode;
            _grid.Columns[ColShiftBackFineIdx].Visible = _isEditMode;
            _grid.Columns[ColShiftFwdFineIdx].Visible = _isEditMode;
            _grid.Columns[ColShiftFwdCoarseIdx].Visible = _isEditMode;

            _grid.ColumnHeadersVisible = _isEditMode;
            _grid.CellBorderStyle = _isEditMode
                ? DataGridViewCellBorderStyle.Single
                : DataGridViewCellBorderStyle.None;
            _grid.ReadOnly = !_isEditMode;
            _grid.DefaultCellStyle.Font = _isEditMode ? _editGridFont : _displayGridFont;
            _grid.AutoResizeRows(DataGridViewAutoSizeRowsMode.DisplayedCells);

            if (!_isEditMode && _lastHighlightedRow >= 0 && _lastHighlightedRow < _grid.Rows.Count)
            {
                EnsureRowVisibleWithContext(_lastHighlightedRow);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CancelBeatDetection();
                _pollTimer?.Stop();
                _pollTimer?.Dispose();
                _toolTip?.Dispose();
                _fetchMenu?.Dispose();
                _autoSyncMenu?.Dispose();
                _editGridFont?.Dispose();
                _displayGridFont?.Dispose();
                _durationBadgeFont?.Dispose();
                _autoTimeFont?.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (!_isEditMode)
            {
                if (keyData == (Keys.Alt | Keys.Left)) { SeekRelative(-1000); return true; }
                if (keyData == (Keys.Alt | Keys.Right)) { SeekRelative(1000); return true; }
                return base.ProcessCmdKey(ref msg, keyData);
            }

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

        private static Color BlendColor(Color baseColor, Color targetColor, double amount)
        {
            int r = (int)Math.Round(baseColor.R + (targetColor.R - baseColor.R) * amount);
            int g = (int)Math.Round(baseColor.G + (targetColor.G - baseColor.G) * amount);
            int b = (int)Math.Round(baseColor.B + (targetColor.B - baseColor.B) * amount);
            return Color.FromArgb(255, Math.Max(0, Math.Min(255, r)), Math.Max(0, Math.Min(255, g)), Math.Max(0, Math.Min(255, b)));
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
                    ? BlendColor(_bgColor, Color.Black, 0.05)
                    : BlendColor(_bgColor, Color.White, 0.07);
                _borderColor = isLight
                    ? BlendColor(_bgColor, Color.Black, 0.20)
                    : BlendColor(_bgColor, Color.White, 0.18);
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
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(0, ToolbarControlHeight),
                MaximumSize = new Size(0, ToolbarControlHeight),
                FlatStyle = FlatStyle.Flat,
                BackColor = isPrimary ? _accentColor : _bgColor,
                ForeColor = isPrimary ? Color.White : _fgColor,
                Padding = new Padding(6, 0, 6, 0),
                Margin = new Padding(2, 2, 2, 2),
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderColor = _borderColor;
            btn.Click += onClick;
            _toolTip.SetToolTip(btn, tooltip);
            return btn;
        }

        private Button MakeIconButton(string symbol, string tooltip, EventHandler onClick, bool isPrimary = false)
        {
            var btn = new Button
            {
                Text = symbol,
                Width = 28,
                Height = ToolbarControlHeight,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI Symbol", 9.5f, FontStyle.Regular),
                BackColor = isPrimary ? _accentColor : _bgColor,
                ForeColor = isPrimary ? Color.White : _fgColor,
                Padding = new Padding(0),
                Margin = new Padding(2, 2, 2, 2),
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderColor = _borderColor;
            btn.Click += onClick;
            _toolTip.SetToolTip(btn, tooltip);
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
            UpdateSaveButtonState();
        }

        private void UpdateSaveButtonState()
        {
            if (_btnSave == null) return;
            _btnSave.BackColor = _isDirty ? _accentColor : _bgColor;
            _btnSave.ForeColor = _isDirty ? Color.White : _fgColor;
        }

        public void OnTrackChanged()
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)HandleTrackChanged);
                return;
            }
            HandleTrackChanged();
        }

        public void OnLyricsReady()
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)HandleLyricsReady);
                return;
            }
            HandleLyricsReady();
        }

        private void HandleTrackChanged()
        {
            string newUrl = _mbApi.NowPlaying_GetFileUrl();

            if (string.IsNullOrEmpty(newUrl))
            {
                if (!string.IsNullOrEmpty(_currentFileUrl))
                {
                    SetStatus("Playback ended — lyrics kept in editor.");
                }
                return;
            }

            if (string.Equals(newUrl, _currentFileUrl, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (_isDirty && !string.IsNullOrEmpty(_currentFileUrl))
            {
                _drafts[_currentFileUrl] = _doc.Clone();
                _chkLoopSelection.Checked = false;
                SetStatus("Track ended/changed — unsaved edits preserved. Click 'Save' or '↻' to switch.");
                return;
            }

            LoadCurrentTrackLyrics(forceReload: false);
        }

        private void HandleLyricsReady()
        {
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
                    SetEditMode(true);
                    RefreshGrid(selectRow: _doc.Lines.Count > 0 ? 0 : -1);
                    SetStatus($"Restored unsaved draft ({_doc.Lines.Count} line(s)).");
                    return;
                }

                string lyrics = _mbApi.NowPlaying_GetLyrics();
                if (string.IsNullOrEmpty(lyrics) && _mbApi.NowPlaying_GetDownloadedLyrics != null)
                {
                    lyrics = _mbApi.NowPlaying_GetDownloadedLyrics();
                }
                if (string.IsNullOrEmpty(lyrics) && _mbApi.Library_GetLyrics != null)
                {
                    lyrics = _mbApi.Library_GetLyrics(_currentFileUrl, Plugin.LyricsType.NotSpecified);
                }

                _doc = LrcDocument.Parse(lyrics);
                _isDirty = false;
                _history.Clear();
                _lastHighlightedRow = -1;
                CancelBeatDetection();
                _audioAnalysis = null;
                _audioAnalysisFileUrl = null;
                _beats = BeatTrackResult.Empty;
                _beatsFileUrl = null;
                _cachedWhisperWords = null;
                _cachedWhisperFileUrl = null;
                _cachedWhisperModel = null;
                _cachedWhisperIsFullSong = false;
                _chkLoopSelection.Checked = false;
                UpdateTrackLabel();
                SetEditMode(!_doc.HasTimedLyrics);
                RefreshGrid(selectRow: _doc.Lines.Count > 0 ? 0 : -1);
                if (_chkShowBeats.Checked)
                {
                    StartBeatDetection(showStatus: false);
                }
                SetStatus($"Loaded {_doc.Lines.Count} line(s).");
            }
            catch (Exception ex)
            {
                SetStatus("Error loading lyrics: " + ex.Message);
            }
        }

        private void RefreshGrid(int selectRow = -1, IList<int> selectRows = null)
        {
            _updatingGrid = true;
            try
            {
                int firstDisplayed = _grid.FirstDisplayedScrollingRowIndex;
                _grid.Rows.Clear();
                for (int i = 0; i < _doc.Lines.Count; i++)
                {
                    var line = _doc.Lines[i];
                    int rowIdx = _grid.Rows.Add(
                        (i + 1).ToString(),
                        line.FormattedTimestamp,
                        "«", "‹", "›", "»",
                        line.Text);
                    if (!string.IsNullOrEmpty(line.AutoNote))
                    {
                        _grid.Rows[rowIdx].Cells[ColTimeIdx].ToolTipText = line.AutoNote;
                    }
                }

                if (selectRows != null && selectRows.Count > 0)
                {
                    _grid.ClearSelection();
                    int firstValid = -1;
                    foreach (int r in selectRows)
                    {
                        if (r >= 0 && r < _grid.Rows.Count)
                        {
                            _grid.Rows[r].Selected = true;
                            if (firstValid < 0) firstValid = r;
                        }
                    }
                    if (firstValid >= 0)
                    {
                        _grid.CurrentCell = _grid.Rows[firstValid].Cells[_isEditMode ? ColTimeIdx : ColTextIdx];
                    }
                }
                else if (selectRow >= 0 && selectRow < _grid.Rows.Count)
                {
                    _grid.ClearSelection();
                    _grid.Rows[selectRow].Selected = true;
                    _grid.CurrentCell = _grid.Rows[selectRow].Cells[_isEditMode ? ColTimeIdx : ColTextIdx];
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

            int focusRow = GetPrimarySelectedRow();
            if (focusRow >= 0)
            {
                EnsureRowVisibleWithContext(focusRow);
            }

            if (_chkLoopSelection.Checked)
            {
                UpdateLoopRangeFromSelection(seekToStart: false);
            }
        }

        private void EnsureRowVisibleWithContext(int rowIndex)
        {
            if (_grid.Rows.Count == 0 || rowIndex < 0 || rowIndex >= _grid.Rows.Count) return;

            int visibleRows = _grid.DisplayedRowCount(includePartialRow: false);
            if (visibleRows <= 1) return;

            // Keep ~18% (15-20%) of the visible rows as context above and below the target line.
            int margin = Math.Max(1, (int)Math.Round(visibleRows * 0.18));
            if (margin * 2 >= visibleRows)
            {
                margin = Math.Max(0, (visibleRows - 1) / 2);
            }

            int first = _grid.FirstDisplayedScrollingRowIndex;
            if (first < 0) first = 0;

            int maxFirst = Math.Max(0, _grid.Rows.Count - visibleRows);
            int targetFirst = first;

            if (rowIndex < first + margin)
            {
                targetFirst = Math.Max(0, rowIndex - margin);
            }
            else if (rowIndex > first + visibleRows - 1 - margin)
            {
                targetFirst = Math.Min(maxFirst, rowIndex - (visibleRows - 1 - margin));
            }

            targetFirst = Math.Max(0, Math.Min(maxFirst, targetFirst));
            if (targetFirst != first && targetFirst < _grid.Rows.Count)
            {
                _grid.FirstDisplayedScrollingRowIndex = targetFirst;
            }
        }

        private void Grid_SelectionChanged(object sender, EventArgs e)
        {
            if (_updatingGrid) return;

            int focusRow = GetPrimarySelectedRow();
            if (focusRow >= 0 && (_grid.SelectedRows.Count <= 1 || Control.MouseButtons != MouseButtons.Left))
            {
                EnsureRowVisibleWithContext(focusRow);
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
                _btnPlayPause.Text = state == Plugin.PlayState.Playing ? "⏸" : "▶";

                if (!IsEditingNowPlayingTrack())
                {
                    if (_pendingSeekMs.HasValue && --_pendingSeekAttempts <= 0)
                    {
                        _pendingSeekMs = null;
                    }
                    return;
                }

                int dur = _mbApi.NowPlaying_GetDuration();
                if (_pendingSeekMs.HasValue)
                {
                    if ((state == Plugin.PlayState.Playing || state == Plugin.PlayState.Paused) && dur > 0)
                    {
                        int target = Math.Min(_pendingSeekMs.Value, Math.Max(0, dur - 50));
                        if (_mbApi.Player_SetPosition(target))
                        {
                            _pendingSeekMs = null;
                            _currentPosMs = target;
                        }
                    }
                    if (_pendingSeekMs.HasValue && --_pendingSeekAttempts <= 0)
                    {
                        _pendingSeekMs = null;
                    }
                }

                int pos = _mbApi.Player_GetPosition();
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
                        if ((!_isEditMode || (_chkAutoFollow.Checked && !_chkTapMode.Checked)) && !_grid.IsCurrentCellInEditMode)
                        {
                            EnsureRowVisibleWithContext(active);
                        }
                    }
                }
                else if (active >= 0 && active < _grid.Rows.Count && state == Plugin.PlayState.Playing)
                {
                    _grid.InvalidateRow(active);
                }
                else if (active < 0 && state == Plugin.PlayState.Playing)
                {
                    int firstTimed = _doc.FindFirstTimedLineIndex();
                    if (firstTimed >= 0 && firstTimed < _grid.Rows.Count)
                    {
                        _grid.InvalidateRow(firstTimed);
                    }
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

            // Light, clean custom paint for inline shift buttons
            if (IsShiftColumn(e.ColumnIndex))
            {
                e.Handled = true;
                bool sel = (e.State & DataGridViewElementStates.Selected) != 0;
                Color cellBg = sel
                    ? BlendColor(_accentColor, _bgColor, 0.15)
                    : BlendColor(_bgColor, _fgColor, 0.03);
                Color glyphColor = sel
                    ? Color.FromArgb(235, Color.White)
                    : BlendColor(_fgColor, _bgColor, 0.45);
                Color boxBorder = sel
                    ? BlendColor(_accentColor, Color.White, 0.25)
                    : BlendColor(_bgColor, _fgColor, 0.12);

                using (var bgBrush = new SolidBrush(cellBg))
                {
                    e.Graphics.FillRectangle(bgBrush, e.CellBounds);
                }

                var innerRect = new Rectangle(e.CellBounds.Left + 1, e.CellBounds.Top + 1, Math.Max(1, e.CellBounds.Width - 3), Math.Max(1, e.CellBounds.Height - 3));
                using (var borderPen = new Pen(boxBorder))
                {
                    e.Graphics.DrawRectangle(borderPen, innerRect);
                }

                string symbol = Convert.ToString(e.FormattedValue) ?? string.Empty;
                TextRenderer.DrawText(
                    e.Graphics,
                    symbol,
                    e.CellStyle.Font,
                    e.CellBounds,
                    glyphColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                return;
            }

            if (e.ColumnIndex != ColTimeIdx && e.ColumnIndex != ColTextIdx) return;

            var line = _doc.Lines[e.RowIndex];
            if (!line.TimestampMs.HasValue) return;

            bool isSelected = (e.State & DataGridViewElementStates.Selected) != 0;
            bool isActive = e.RowIndex == _lastHighlightedRow && IsEditingNowPlayingTrack();
            double? progressOpt = IsEditingNowPlayingTrack()
                ? _doc.GetLineProgress(e.RowIndex, _currentPosMs, _currentDurMs)
                : null;
            double progress = progressOpt ?? 0.0;

            e.Handled = true;

            Color baseBg = isSelected
                ? e.CellStyle.SelectionBackColor
                : (isActive ? _activeRowColor : e.CellStyle.BackColor);

            using (var bgBrush = new SolidBrush(baseBg))
            {
                e.Graphics.FillRectangle(bgBrush, e.CellBounds);
            }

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

                var barRect = new Rectangle(e.CellBounds.Left, e.CellBounds.Bottom - 3, fillWidth, 3);
                using (var barBrush = new SolidBrush(_progressBarColor))
                {
                    e.Graphics.FillRectangle(barBrush, barRect);
                }
            }

            // Optional beat markers: subtle vertical bars in the Lyrics column background
            if (e.ColumnIndex == ColTextIdx && _chkShowBeats.Checked && _beats.HasBeats)
            {
                var span = _doc.GetLineTimeSpan(e.RowIndex, _currentDurMs);
                if (span != null && span.Item2 > span.Item1)
                {
                    _beats.GetBeatRangeIndices(span.Item1, span.Item2, out int bStart, out int bEnd);
                    if (bEnd > bStart)
                    {
                        double spanMs = span.Item2 - span.Item1;
                        Color minorColor = isSelected
                            ? Color.FromArgb(65, Color.White)
                            : Color.FromArgb(42, _fgColor);
                        Color majorColor = isSelected
                            ? Color.FromArgb(115, Color.White)
                            : Color.FromArgb(80, _fgColor);

                        using (var minorPen = new Pen(minorColor, 1f))
                        using (var majorPen = new Pen(majorColor, 1f))
                        {
                            for (int b = bStart; b < bEnd; b++)
                            {
                                double frac = (_beats.BeatsMs[b] - span.Item1) / spanMs;
                                int x = e.CellBounds.Left + (int)Math.Round(e.CellBounds.Width * frac);
                                if (x > e.CellBounds.Left && x < e.CellBounds.Right - 1)
                                {
                                    var pen = (b % 4 == 0) ? majorPen : minorPen;
                                    e.Graphics.DrawLine(pen, x, e.CellBounds.Top + 1, x, e.CellBounds.Bottom - 2);
                                }
                            }
                        }
                    }
                }
            }

            // Intro progress bar along the top edge of the first timed line before it starts
            if (IsEditingNowPlayingTrack() && e.RowIndex == _doc.FindFirstTimedLineIndex())
            {
                double? introProgress = _doc.GetIntroProgress(_currentPosMs);
                if (introProgress.HasValue)
                {
                    var trackRect = new Rectangle(e.CellBounds.Left, e.CellBounds.Top, e.CellBounds.Width, 3);
                    using (var trackBrush = new SolidBrush(BlendColor(baseBg, _fgColor, 0.12)))
                    {
                        e.Graphics.FillRectangle(trackBrush, trackRect);
                    }

                    int introFillWidth = (int)Math.Round(e.CellBounds.Width * Math.Min(1.0, Math.Max(0.0, introProgress.Value)));
                    if (introFillWidth > 0)
                    {
                        var introBarRect = new Rectangle(e.CellBounds.Left, e.CellBounds.Top, introFillWidth, 3);
                        using (var introBrush = new SolidBrush(_progressBarColor))
                        {
                            e.Graphics.FillRectangle(introBrush, introBarRect);
                        }
                    }
                }
            }

            if (e.ColumnIndex == ColTimeIdx)
            {
                bool isLowConfAuto = line.IsAutoTimed && line.AutoConfidence < 0.25f;
                Color stripColor = line.IsAutoTimed
                    ? (isLowConfAuto ? BlendColor(_autoTimedColor, _bgColor, 0.45) : _autoTimedColor)
                    : (isActive ? _progressBarColor : (progress >= 1.0 ? _timedPassedColor : _timedUpcomingColor));

                if (isLowConfAuto)
                {
                    using (var dashPen = new Pen(stripColor, 2f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot })
                    {
                        e.Graphics.DrawLine(dashPen, e.CellBounds.Left + 1, e.CellBounds.Top + 1, e.CellBounds.Left + 1, e.CellBounds.Bottom - 2);
                    }
                }
                else
                {
                    var stripRect = new Rectangle(e.CellBounds.Left, e.CellBounds.Top + 1, 3, Math.Max(1, e.CellBounds.Height - 2));
                    using (var stripBrush = new SolidBrush(stripColor))
                    {
                        e.Graphics.FillRectangle(stripBrush, stripRect);
                    }
                }

                if (!isActive && progress >= 1.0)
                {
                    var passedRect = new Rectangle(e.CellBounds.Left + 3, e.CellBounds.Bottom - 2, Math.Max(0, e.CellBounds.Width - 3), 2);
                    using (var passedBrush = new SolidBrush(line.IsAutoTimed ? stripColor : _timedPassedColor))
                    {
                        e.Graphics.FillRectangle(passedBrush, passedRect);
                    }
                }
            }

            // Highlight individual words matched by Whisper AI in Edit mode
            if (e.ColumnIndex == ColTextIdx && _isEditMode && line.IsAutoTimed &&
                line.AutoMatchedWordIndices != null && line.AutoMatchedWordIndices.Count > 0 &&
                !string.IsNullOrEmpty(line.Text))
            {
                var spans = WordToLineAligner.GetWordSpans(line.Text);
                var font = e.CellStyle.Font ?? _editGridFont;
                const TextFormatFlags measureFlags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
                int padLeft = e.CellBounds.Left + 3;
                int textHeight = TextRenderer.MeasureText(e.Graphics, "Ay", font, Size.Empty, measureFlags).Height;
                int topY = e.CellBounds.Top + Math.Max(1, (e.CellBounds.Height - textHeight) / 2);

                Color pillColor = isSelected
                    ? Color.FromArgb(75, Color.White)
                    : Color.FromArgb(48, _autoTimedColor);
                Color underlineColor = isSelected
                    ? Color.FromArgb(190, Color.White)
                    : Color.FromArgb(175, _autoTimedColor);

                using (var pillBrush = new SolidBrush(pillColor))
                using (var underPen = new Pen(underlineColor, 1.5f))
                {
                    int wIdx = 0;
                    while (wIdx < spans.Count)
                    {
                        if (!line.AutoMatchedWordIndices.Contains(wIdx))
                        {
                            wIdx++;
                            continue;
                        }

                        // Merge contiguous matched words into a single span (including intervening spaces/punctuation)
                        int runEnd = wIdx;
                        while (runEnd + 1 < spans.Count && line.AutoMatchedWordIndices.Contains(runEnd + 1))
                        {
                            runEnd++;
                        }

                        int charStart = spans[wIdx].Item1;
                        int charEnd = spans[runEnd].Item1 + spans[runEnd].Item2;
                        int charLen = charEnd - charStart;

                        int xOffset = charStart > 0
                            ? TextRenderer.MeasureText(e.Graphics, line.Text.Substring(0, charStart), font, Size.Empty, measureFlags).Width
                            : 0;
                        int runWidth = TextRenderer.MeasureText(e.Graphics, line.Text.Substring(charStart, charLen), font, Size.Empty, measureFlags).Width;

                        int left = padLeft + xOffset;
                        int right = Math.Min(e.CellBounds.Right - 4, left + runWidth);
                        if (right > left + 1)
                        {
                            e.Graphics.FillRectangle(pillBrush, left - 1, topY, (right - left) + 2, textHeight);
                            e.Graphics.DrawLine(underPen, left, topY + textHeight, right, topY + textHeight);
                        }

                        wIdx = runEnd + 1;
                    }
                }
            }

            if (e.ColumnIndex == ColTimeIdx && line.IsAutoTimed)
            {
                e.Paint(e.ClipBounds, DataGridViewPaintParts.Border);
                bool isLowConfAuto = line.AutoConfidence < 0.25f;
                Color autoTextColor = isSelected
                    ? Color.FromArgb(isLowConfAuto ? 185 : 235, Color.White)
                    : (isLowConfAuto ? BlendColor(_autoTimedColor, _bgColor, 0.40) : _autoTimedColor);
                string displayTime = isLowConfAuto
                    ? "~" + line.FormattedTimestamp.Trim('[', ']')
                    : line.FormattedTimestamp;
                var textRect = new Rectangle(e.CellBounds.Left + 5, e.CellBounds.Top, Math.Max(1, e.CellBounds.Width - 6), e.CellBounds.Height);
                TextRenderer.DrawText(
                    e.Graphics,
                    displayTime,
                    _autoTimeFont,
                    textRect,
                    autoTextColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            else
            {
                e.Paint(e.ClipBounds, DataGridViewPaintParts.Border | DataGridViewPaintParts.ContentForeground);
            }

            // In Edit mode, draw the line's duration in milliseconds (greyed out) on the right side of the Lyrics cell.
            if (e.ColumnIndex == ColTextIdx && _isEditMode)
            {
                int? durMs = _doc.GetLineDurationMs(e.RowIndex, _currentDurMs);
                if (durMs.HasValue)
                {
                    string durLabel = $"{durMs.Value} ms";
                    var textSize = TextRenderer.MeasureText(e.Graphics, durLabel, _durationBadgeFont, Size.Empty, TextFormatFlags.NoPadding);
                    int badgeWidth = textSize.Width + 10;
                    if (e.CellBounds.Width > badgeWidth + 24)
                    {
                        var badgeRect = new Rectangle(
                            e.CellBounds.Right - badgeWidth - 2,
                            e.CellBounds.Top + 1,
                            badgeWidth,
                            Math.Max(1, e.CellBounds.Height - 4));

                        using (var badgeBg = new SolidBrush(Color.FromArgb(215, baseBg)))
                        {
                            e.Graphics.FillRectangle(badgeBg, badgeRect);
                        }

                        Color durColor = isSelected
                            ? Color.FromArgb(200, Color.White)
                            : BlendColor(_fgColor, _bgColor, 0.55);

                        TextRenderer.DrawText(
                            e.Graphics,
                            durLabel,
                            _durationBadgeFont,
                            badgeRect,
                            durColor,
                            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    }
                }
            }
        }

        private void Grid_CellMouseDown(object sender, DataGridViewCellMouseEventArgs e)
        {
            _pendingMultiShiftSelection = null;
            _deselectDisplayRowIndex = -1;

            if (e.RowIndex < 0) return;

            if (!_isEditMode && e.Button == MouseButtons.Left && e.Clicks == 1)
            {
                if (_grid.Rows[e.RowIndex].Selected && _grid.SelectedRows.Count == 1)
                {
                    _deselectDisplayRowIndex = e.RowIndex;
                }
                return;
            }

            if (!IsShiftColumn(e.ColumnIndex)) return;

            // Preserve multi-row selection if user clicks an inline shift button on one of the selected rows.
            if (_grid.SelectedRows.Count > 1 && _grid.Rows[e.RowIndex].Selected)
            {
                _pendingMultiShiftSelection = GetSelectedRowIndices();
            }
        }

        private void Grid_CellClick(object sender, DataGridViewCellEventArgs e)
        {
            if (!_isEditMode && e.RowIndex >= 0 && _deselectDisplayRowIndex == e.RowIndex)
            {
                _deselectDisplayRowIndex = -1;
                _updatingGrid = true;
                try
                {
                    _grid.ClearSelection();
                    _grid.CurrentCell = null;
                }
                finally
                {
                    _updatingGrid = false;
                }
            }
        }

        private void Grid_CellContentClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _doc.Lines.Count || !IsShiftColumn(e.ColumnIndex)) return;

            int deltaMs = 0;
            switch (e.ColumnIndex)
            {
                case ColShiftBackCoarseIdx: deltaMs = -250; break;
                case ColShiftBackFineIdx: deltaMs = -50; break;
                case ColShiftFwdFineIdx: deltaMs = 50; break;
                case ColShiftFwdCoarseIdx: deltaMs = 250; break;
            }

            var targets = (_pendingMultiShiftSelection != null && _pendingMultiShiftSelection.Count > 1)
                ? _pendingMultiShiftSelection
                : GetSelectedRowIndices();
            _pendingMultiShiftSelection = null;

            if (targets.Count == 0 || !targets.Contains(e.RowIndex))
            {
                targets = new List<int> { e.RowIndex };
            }

            ShiftSpecificLines(targets, deltaMs);
        }

        private void ShiftSpecificLines(List<int> rowIndices, int deltaMs)
        {
            if (rowIndices == null || rowIndices.Count == 0) return;

            _history.PushSnapshot(_doc);
            int changed = 0;
            foreach (int idx in rowIndices)
            {
                changed += _doc.ShiftTimestamps(idx, idx, deltaMs);
            }

            if (changed == 0)
            {
                _doc = _history.Undo(_doc);
                SetStatus("No timed line(s) to shift.");
                return;
            }

            MarkDirty();
            _updatingGrid = true;
            try
            {
                foreach (int idx in rowIndices)
                {
                    if (idx >= 0 && idx < _grid.Rows.Count)
                    {
                        _grid.Rows[idx].Cells[ColTimeIdx].Value = _doc.Lines[idx].FormattedTimestamp;
                        _grid.InvalidateRow(idx);
                    }
                }

                // Restore multi-selection so repeated clicks keep acting on the same selected lines.
                if (rowIndices.Count > 1)
                {
                    _grid.ClearSelection();
                    foreach (int idx in rowIndices)
                    {
                        if (idx >= 0 && idx < _grid.Rows.Count)
                        {
                            _grid.Rows[idx].Selected = true;
                        }
                    }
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

            _grid.Invalidate();
            string sign = deltaMs >= 0 ? "+" : "";
            SetStatus($"Shifted {changed} line(s) by {sign}{deltaMs}ms.");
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

        private void JumpToLine(int row, int leadInMs)
        {
            if (row < 0 || row >= _doc.Lines.Count) return;

            var state = _mbApi.Player_GetPlayState();
            bool sameTrack = IsEditingNowPlayingTrack();
            var ts = _doc.Lines[row].TimestampMs;
            bool isEstimated = false;

            if (!ts.HasValue)
            {
                if (_isEditMode)
                {
                    int dur = sameTrack ? _mbApi.NowPlaying_GetDuration() : _currentDurMs;
                    ts = _doc.EstimateUntimedLineMs(row, dur);
                    isEstimated = true;

                    _history.PushSnapshot(_doc);
                    var line = _doc.Lines[row];
                    line.TimestampMs = ts.Value;
                    line.IsAutoTimed = true;
                    line.AutoConfidence = 0f;
                    line.AutoNote = "Temporary estimated time (double-click) — not confirmed";
                    line.AutoMatchedWordIndices = null;
                    MarkDirty();

                    _updatingGrid = true;
                    _grid.Rows[row].Cells[ColTimeIdx].Value = line.FormattedTimestamp;
                    _grid.Rows[row].Cells[ColTimeIdx].ToolTipText = line.AutoNote;
                    _updatingGrid = false;
                    _grid.Invalidate();
                }
                else
                {
                    if (!sameTrack && !string.IsNullOrEmpty(_currentFileUrl))
                    {
                        _mbApi.NowPlayingList_PlayNow(_currentFileUrl);
                        SetStatus($"Line {row + 1} has no timestamp yet — started playing track.");
                    }
                    else if (state != Plugin.PlayState.Playing)
                    {
                        if ((state == Plugin.PlayState.Stopped || state == Plugin.PlayState.Undefined) && !string.IsNullOrEmpty(_currentFileUrl))
                        {
                            _mbApi.NowPlayingList_PlayNow(_currentFileUrl);
                        }
                        else
                        {
                            _mbApi.Player_PlayPause();
                        }
                        SetStatus($"Line {row + 1} has no timestamp yet — started playback.");
                    }
                    else
                    {
                        SetStatus($"Line {row + 1} does not have a timestamp yet.");
                    }
                    return;
                }
            }

            int target = Math.Max(0, ts.Value + leadInMs);
            string estTag = isEstimated ? " (estimated)" : "";

            if (!sameTrack && !string.IsNullOrEmpty(_currentFileUrl))
            {
                _pendingSeekMs = target;
                _pendingSeekAttempts = 40;
                _mbApi.NowPlayingList_PlayNow(_currentFileUrl);
                SetStatus($"Starting track at line {row + 1} ({LrcDocument.FormatClock(target)}{estTag})...");
                return;
            }

            if (state == Plugin.PlayState.Stopped || state == Plugin.PlayState.Undefined)
            {
                _pendingSeekMs = target;
                _pendingSeekAttempts = 40;
                if (!string.IsNullOrEmpty(_currentFileUrl))
                {
                    _mbApi.NowPlayingList_PlayNow(_currentFileUrl);
                }
                else
                {
                    _mbApi.Player_PlayPause();
                }
                SetStatus($"Starting playback at line {row + 1} ({LrcDocument.FormatClock(target)}{estTag})...");
                return;
            }

            bool ok = _mbApi.Player_SetPosition(target);
            if (!ok)
            {
                _pendingSeekMs = target;
                _pendingSeekAttempts = 40;
                _mbApi.Player_PlayPause();
                SetStatus($"Starting playback at line {row + 1} ({LrcDocument.FormatClock(target)}{estTag})...");
                return;
            }

            _pendingSeekMs = null;
            _currentPosMs = target;
            _clockLabel.Text = $"{LrcDocument.FormatClock(target)} / {LrcDocument.FormatClock(_currentDurMs)}";
            int oldRow = _lastHighlightedRow;
            _lastHighlightedRow = _doc.FindActiveLineIndex(target);
            if (oldRow >= 0 && oldRow < _grid.Rows.Count) _grid.InvalidateRow(oldRow);
            if (_lastHighlightedRow >= 0 && _lastHighlightedRow < _grid.Rows.Count) _grid.InvalidateRow(_lastHighlightedRow);
            SetStatus($"Jumped to line {row + 1} ({LrcDocument.FormatClock(target)}{estTag}).");
        }

        private void JumpToSelectedLine(int leadInMs)
        {
            JumpToLine(GetPrimarySelectedRow(), leadInMs);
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
            _grid.Rows[row].Cells[ColTimeIdx].Value = _doc.Lines[row].FormattedTimestamp;
            _updatingGrid = false;

            int nextRow = advance && row + 1 < _doc.Lines.Count ? row + 1 : row;
            _grid.ClearSelection();
            _grid.Rows[nextRow].Selected = true;
            _grid.CurrentCell = _grid.Rows[nextRow].Cells[ColTimeIdx];
            EnsureRowVisibleWithContext(nextRow);
            _grid.Invalidate();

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
            RefreshGrid(selectRows: indices);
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
            RefreshGrid(selectRows: indices);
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
            string text = null;
            bool convertedFromGoogle = false;

            if (Clipboard.ContainsText(TextDataFormat.Html))
            {
                string html = Clipboard.GetText(TextDataFormat.Html);
                if (GoogleLyricsConverter.TryExtractFromHtml(html, out string googleLyrics))
                {
                    text = googleLyrics;
                    convertedFromGoogle = true;
                }
            }

            if (string.IsNullOrEmpty(text))
            {
                if (!Clipboard.ContainsText())
                {
                    SetStatus("Clipboard does not contain text.");
                    return;
                }
                text = Clipboard.GetText();
            }

            _history.PushSnapshot(_doc);
            _doc = LrcDocument.Parse(text);
            MarkDirty();
            RefreshGrid(_doc.Lines.Count > 0 ? 0 : -1);
            SetStatus(convertedFromGoogle
                ? $"Pasted & converted Google lyrics ({_doc.Lines.Count} line(s))."
                : $"Loaded {_doc.Lines.Count} line(s) from clipboard.");
        }

        private void FetchFromMusicBeeDownloaded()
        {
            try
            {
                string downloaded = _mbApi.NowPlaying_GetDownloadedLyrics?.Invoke();
                if (string.IsNullOrWhiteSpace(downloaded))
                {
                    SetStatus("MusicBee has no downloaded lyrics cached for this track yet. Try LRCLIB or Google.");
                    return;
                }

                _history.PushSnapshot(_doc);
                _doc = LrcDocument.Parse(downloaded);
                MarkDirty();
                RefreshGrid(_doc.Lines.Count > 0 ? 0 : -1);
                SetStatus($"Loaded {_doc.Lines.Count} line(s) from MusicBee downloaded lyrics.");
            }
            catch (Exception ex)
            {
                SetStatus("Failed reading MusicBee downloaded lyrics: " + ex.Message);
            }
        }

        private async Task FetchFromLrclibAsync()
        {
            string artist = _mbApi.NowPlaying_GetFileTag(Plugin.MetaDataType.Artist) ?? string.Empty;
            string title = _mbApi.NowPlaying_GetFileTag(Plugin.MetaDataType.TrackTitle) ?? string.Empty;
            string album = _mbApi.NowPlaying_GetFileTag(Plugin.MetaDataType.Album) ?? string.Empty;
            int durationSec = Math.Max(0, _mbApi.NowPlaying_GetDuration() / 1000);

            if (string.IsNullOrWhiteSpace(title))
            {
                SetStatus("No track title available to search LRCLIB.");
                return;
            }

            SetStatus($"Searching LRCLIB for {artist} — {title}...");
            try
            {
                var serializer = new JavaScriptSerializer();
                string foundLyrics = null;
                bool isSynced = false;

                string exactUrl = $"https://lrclib.net/api/get?artist_name={Uri.EscapeDataString(artist)}&track_name={Uri.EscapeDataString(title)}";
                if (!string.IsNullOrWhiteSpace(album))
                    exactUrl += $"&album_name={Uri.EscapeDataString(album)}";
                if (durationSec > 0)
                    exactUrl += $"&duration={durationSec}";

                using (var resp = await SharedHttpClient.GetAsync(exactUrl))
                {
                    if (resp.IsSuccessStatusCode)
                    {
                        string json = await resp.Content.ReadAsStringAsync();
                        var dict = serializer.Deserialize<Dictionary<string, object>>(json);
                        foundLyrics = ExtractLrclibLyrics(dict, out isSynced);
                    }
                }

                if (string.IsNullOrWhiteSpace(foundLyrics))
                {
                    string query = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} {title}";
                    string searchUrl = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}";
                    using (var resp = await SharedHttpClient.GetAsync(searchUrl))
                    {
                        if (resp.IsSuccessStatusCode)
                        {
                            string json = await resp.Content.ReadAsStringAsync();
                            var list = serializer.Deserialize<List<Dictionary<string, object>>>(json);
                            if (list != null)
                            {
                                // Prefer first result with syncedLyrics, otherwise first with plainLyrics.
                                foreach (var item in list)
                                {
                                    var candidate = ExtractLrclibLyrics(item, out bool synced);
                                    if (!string.IsNullOrWhiteSpace(candidate))
                                    {
                                        foundLyrics = candidate;
                                        isSynced = synced;
                                        if (synced) break;
                                    }
                                }
                            }
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(foundLyrics))
                {
                    SetStatus("No lyrics found on LRCLIB for this track.");
                    return;
                }

                _history.PushSnapshot(_doc);
                _doc = LrcDocument.Parse(foundLyrics);
                MarkDirty();
                RefreshGrid(_doc.Lines.Count > 0 ? 0 : -1);
                SetStatus($"Fetched {(isSynced ? "synced LRC" : "plain")} lyrics from LRCLIB ({_doc.Lines.Count} line(s)).");
            }
            catch (Exception ex)
            {
                SetStatus("LRCLIB lookup failed: " + ex.Message);
            }
        }

        private static string ExtractLrclibLyrics(Dictionary<string, object> dict, out bool isSynced)
        {
            isSynced = false;
            if (dict == null) return null;

            if (dict.TryGetValue("syncedLyrics", out var syncedObj) && syncedObj is string syncedStr && !string.IsNullOrWhiteSpace(syncedStr))
            {
                isSynced = true;
                return syncedStr;
            }
            if (dict.TryGetValue("plainLyrics", out var plainObj) && plainObj is string plainStr && !string.IsNullOrWhiteSpace(plainStr))
            {
                return plainStr;
            }
            return null;
        }

        private void OpenGoogleLyricsSearch()
        {
            string artist = _mbApi.NowPlaying_GetFileTag(Plugin.MetaDataType.Artist) ?? string.Empty;
            string title = _mbApi.NowPlaying_GetFileTag(Plugin.MetaDataType.TrackTitle) ?? string.Empty;
            string query = $"{artist} {title} lyrics".Trim();
            if (string.IsNullOrWhiteSpace(query))
            {
                SetStatus("No active track to search.");
                return;
            }

            try
            {
                string url = "https://www.google.com/search?q=" + Uri.EscapeDataString(query);
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                SetStatus("Opened Google lyrics search — copy the lyrics and click Paste.");
            }
            catch (Exception ex)
            {
                SetStatus("Could not open browser: " + ex.Message);
            }
        }

        private bool ResolveAutoTimingsBeforeSave(string actionLabel)
        {
            int autoCount = 0;
            for (int i = 0; i < _doc.Lines.Count; i++)
            {
                if (_doc.Lines[i].IsAutoTimed) autoCount++;
            }

            if (autoCount == 0) return true;

            var choice = MessageBox.Show(
                this,
                $"There are {autoCount} unconfirmed auto-timed line(s).\n\n" +
                $"• Yes: Keep them and {actionLabel} all timestamps\n" +
                $"• No: Clear auto-timings and {actionLabel} only confirmed timestamps\n" +
                $"• Cancel: Abort",
                "Unconfirmed Auto-Timings",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Question);

            if (choice == DialogResult.Cancel)
                return false;

            if (choice == DialogResult.No)
            {
                _history.PushSnapshot(_doc);
                for (int i = 0; i < _doc.Lines.Count; i++)
                {
                    if (_doc.Lines[i].IsAutoTimed)
                    {
                        _doc.Lines[i].TimestampMs = null;
                        _doc.Lines[i].IsAutoTimed = false;
                    }
                }
                RefreshGrid(GetPrimarySelectedRow());
            }

            return true;
        }

        private void SaveToTrackTag()
        {
            if (string.IsNullOrEmpty(_currentFileUrl))
            {
                SetStatus("No active track to save to.");
                return;
            }

            if (!ResolveAutoTimingsBeforeSave("save"))
            {
                SetStatus("Save cancelled.");
                return;
            }

            try
            {
                string lrc = _doc.Serialize();
                if (_doc.HasTimedLyrics)
                {
                    // Clear any stale unsynched lyrics first so MusicBee stores a clean [synched] tag instead of [synched/unsynched].
                    _mbApi.Library_SetFileTag(_currentFileUrl, Plugin.MetaDataType.Lyrics, string.Empty);
                    _mbApi.Library_CommitTagsToFile(_currentFileUrl);
                }

                bool ok = _mbApi.Library_SetFileTag(_currentFileUrl, Plugin.MetaDataType.Lyrics, lrc);
                if (ok)
                {
                    _mbApi.Library_CommitTagsToFile(_currentFileUrl);
                    _mbApi.MB_RefreshPanels();
                    foreach (var line in _doc.Lines)
                    {
                        line.ConfirmTiming();
                    }
                    for (int i = 0; i < _grid.Rows.Count; i++)
                    {
                        _grid.Rows[i].Cells[ColTimeIdx].ToolTipText = string.Empty;
                    }
                    _isDirty = false;
                    _drafts.Remove(_currentFileUrl);
                    UpdateTrackLabel();
                    _grid.Invalidate();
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

            if (!ResolveAutoTimingsBeforeSave("export"))
            {
                SetStatus("Export cancelled.");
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
            if (e.ColumnIndex == ColTimeIdx)
            {
                _history.PushSnapshot(_doc);
                if (string.IsNullOrWhiteSpace(rawVal))
                {
                    _doc.Lines[e.RowIndex].TimestampMs = null;
                    _doc.Lines[e.RowIndex].IsAutoTimed = false;
                    MarkDirty();
                }
                else
                {
                    int? parsed = LrcDocument.TryParseTimestamp(rawVal);
                    if (parsed.HasValue)
                    {
                        _doc.Lines[e.RowIndex].TimestampMs = parsed.Value;
                        _doc.Lines[e.RowIndex].IsAutoTimed = false;
                        _grid.Rows[e.RowIndex].Cells[ColTimeIdx].Value = _doc.Lines[e.RowIndex].FormattedTimestamp;
                        MarkDirty();
                    }
                    else
                    {
                        _grid.Rows[e.RowIndex].Cells[ColTimeIdx].Value = _doc.Lines[e.RowIndex].FormattedTimestamp;
                        SetStatus("Invalid timestamp format. Use mm:ss.xx (e.g., 01:23.45).");
                    }
                }
                _grid.InvalidateRow(e.RowIndex);
            }
            else if (e.ColumnIndex == ColTextIdx)
            {
                _history.PushSnapshot(_doc);
                _doc.Lines[e.RowIndex].Text = rawVal;
                MarkDirty();
            }
        }

        private void Grid_CellDoubleClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= _doc.Lines.Count) return;
            if (IsShiftColumn(e.ColumnIndex)) return;
            JumpToLine(e.RowIndex, 0);
        }

        private void Grid_KeyDown(object sender, KeyEventArgs e)
        {
            if (_isEditMode && e.KeyCode == Keys.Delete && !_grid.IsCurrentCellInEditMode)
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

        private void CancelBeatDetection()
        {
            if (_beatCts != null)
            {
                try { _beatCts.Cancel(); } catch { }
                _beatCts.Dispose();
                _beatCts = null;
            }
            var proc = _activeWorkerProcess;
            _activeWorkerProcess = null;
            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited) proc.Kill();
                }
                catch { }
                try { proc.Dispose(); } catch { }
            }
            if (_beatProgressBar != null && !_beatProgressBar.IsDisposed)
            {
                _beatProgressBar.Visible = false;
                _beatProgressBar.Value = 0;
            }
        }

        private void OnShowBeatsChanged()
        {
            if (!_chkShowBeats.Checked)
            {
                CancelBeatDetection();
                _grid.Invalidate();
                SetStatus("Beat markers hidden.");
                return;
            }

            StartBeatDetection(showStatus: true);
        }

        private void StartBeatDetection(bool showStatus)
        {
            string targetUrl = _currentFileUrl;
            if (string.IsNullOrEmpty(targetUrl))
            {
                if (showStatus) SetStatus("No track loaded for beat detection.");
                return;
            }

            if (string.Equals(_beatsFileUrl, targetUrl, StringComparison.OrdinalIgnoreCase) && _beats.HasBeats)
            {
                _grid.Invalidate();
                if (showStatus)
                    SetStatus($"Beats ON (~{_beats.EstimatedBpm:0.#} BPM, {_beats.BeatsMs.Count} beats).");
                return;
            }

            CancelBeatDetection();

            int dur = IsEditingNowPlayingTrack() ? _mbApi.NowPlaying_GetDuration() : _currentDurMs;
            double? bpmHint = null;
            try
            {
                string bpmTag = _mbApi.NowPlaying_GetFileTag(Plugin.MetaDataType.BeatsPerMin);
                if (!string.IsNullOrWhiteSpace(bpmTag) &&
                    double.TryParse(bpmTag.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedBpm) &&
                    parsedBpm >= 40.0 && parsedBpm <= 240.0)
                {
                    bpmHint = parsedBpm;
                }
            }
            catch { }

            // Fast path: if MusicBee already has the sound graph ready, use it immediately.
            try
            {
                if (IsEditingNowPlayingTrack() && dur > 2000 && _mbApi.NowPlaying_GetSoundGraph != null)
                {
                    float[] graph = new float[4096];
                    if (_mbApi.NowPlaying_GetSoundGraph(graph))
                    {
                        var quickResult = BeatDetector.DetectFromSoundGraph(graph, dur, bpmHint);
                        if (quickResult.HasBeats && !quickResult.FromBpmTagFallback)
                        {
                            _beats = quickResult;
                            _beatsFileUrl = targetUrl;
                            _grid.Invalidate();
                            if (showStatus)
                                SetStatus($"Beats ON (~{quickResult.EstimatedBpm:0.#} BPM, {quickResult.BeatsMs.Count} beats).");
                            return;
                        }
                    }
                }
            }
            catch { }

            // Primary path: decode the local audio file asynchronously via Windows Media Foundation with progress reporting.
            if (string.Equals(_audioAnalysisFileUrl, targetUrl, StringComparison.OrdinalIgnoreCase) && _audioAnalysis != null)
            {
                var cachedResult = BeatDetector.DetectFromSoundGraph(_audioAnalysis.BassEnvelope, _audioAnalysis.DurationMs, bpmHint);
                if (cachedResult.HasBeats)
                {
                    _beats = cachedResult;
                    _beatsFileUrl = targetUrl;
                    _grid.Invalidate();
                    if (showStatus)
                        SetStatus($"Beats ON (~{cachedResult.EstimatedBpm:0.#} BPM, {cachedResult.BeatsMs.Count} beats).");
                }
                return;
            }

            if (!File.Exists(targetUrl))
            {
                var fallback = BeatDetector.BuildFallbackFromBpmTag(dur, bpmHint);
                if (fallback.HasBeats)
                {
                    _beats = fallback;
                    _beatsFileUrl = targetUrl;
                    _grid.Invalidate();
                    if (showStatus)
                        SetStatus($"Beats ON (~{fallback.EstimatedBpm:0.#} BPM from BPM tag, {fallback.BeatsMs.Count} beats).");
                }
                else if (showStatus)
                {
                    SetStatus("Beat detection requires a local audio file or BPM tag.");
                }
                return;
            }

            _beatCts = new CancellationTokenSource();
            var ct = _beatCts.Token;
            _beatProgressBar.Value = 0;
            _beatProgressBar.Visible = true;
            SetStatus("Analyzing audio for beats... 0%");

            Task.Run(() =>
            {
                var analysis = MediaFoundationAudioReader.ExtractAnalysis(
                    targetUrl,
                    dur,
                    pct =>
                    {
                        if (ct.IsCancellationRequested || IsDisposed) return;
                        try
                        {
                            BeginInvoke((Action)(() =>
                            {
                                if (ct.IsCancellationRequested || IsDisposed) return;
                                _beatProgressBar.Value = Math.Max(0, Math.Min(100, pct));
                                SetStatus($"Analyzing audio for beats... {pct}%");
                            }));
                        }
                        catch { }
                    },
                    ct);

                if (ct.IsCancellationRequested) return;

                BeatTrackResult result = (analysis != null)
                    ? BeatDetector.DetectFromSoundGraph(analysis.BassEnvelope, analysis.DurationMs, bpmHint)
                    : BeatDetector.BuildFallbackFromBpmTag(dur, bpmHint);

                if (ct.IsCancellationRequested || IsDisposed) return;

                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (ct.IsCancellationRequested || IsDisposed) return;
                        _beatProgressBar.Visible = false;
                        _beatProgressBar.Value = 0;

                        if (!string.Equals(_currentFileUrl, targetUrl, StringComparison.OrdinalIgnoreCase))
                            return;

                        if (analysis != null)
                        {
                            _audioAnalysis = analysis;
                            _audioAnalysisFileUrl = targetUrl;
                        }

                        if (result.HasBeats)
                        {
                            _beats = result;
                            _beatsFileUrl = targetUrl;
                            _grid.Invalidate();
                            string src = result.FromBpmTagFallback ? "BPM tag" : "audio";
                            SetStatus($"Beats ON (~{result.EstimatedBpm:0.#} BPM from {src}, {result.BeatsMs.Count} beats).");
                        }
                        else
                        {
                            SetStatus("Could not detect beats for this audio format (no Media Foundation decoder or BPM tag).");
                        }
                    }));
                }
                catch { }
            }, ct);
        }

        private static string FindWhisperWorkerExe()
        {
            string dllDir = Path.GetDirectoryName(typeof(LyricsSyncerPanel).Assembly.Location) ?? string.Empty;
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? string.Empty;
            string realLocalWorker = !string.IsNullOrEmpty(userProfile)
                ? Path.Combine(userProfile, "AppData", "Local", "MusicBeeLyricsSyncer", "worker", "LyricsSyncer.WhisperWorker.exe")
                : string.Empty;

            // Prefer non-MSIX-virtualized physical paths first so .NET apphost resolves its executable path cleanly under Store MusicBee.
            string[] candidates =
            {
                realLocalWorker,
                Path.Combine(dllDir, "LyricsSyncerWorker", "LyricsSyncer.WhisperWorker.exe"),
                Path.Combine(dllDir, "LyricsSyncer.WhisperWorker.exe"),
                Path.GetFullPath(Path.Combine(dllDir, "..", "..", "..", "worker", "bin", "Release", "net10.0-windows", "LyricsSyncer.WhisperWorker.exe"))
            };

            foreach (var c in candidates)
            {
                if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c;
            }
            return null;
        }

        private void StartWhisperAutoSync(string modelName)
        {
            if (_doc.Lines.Count == 0)
            {
                SetStatus("No lyrics loaded to auto-sync.");
                return;
            }

            string targetUrl = _currentFileUrl;
            if (string.IsNullOrEmpty(targetUrl) || !File.Exists(targetUrl))
            {
                SetStatus("AI Auto-Sync requires a local audio file.");
                return;
            }

            string workerExe = FindWhisperWorkerExe();
            if (string.IsNullOrEmpty(workerExe))
            {
                SetStatus("Whisper worker not found (LyricsSyncerWorker\\LyricsSyncer.WhisperWorker.exe). Run deploy.ps1 first.");
                return;
            }

            bool allConfirmed = true;
            foreach (var l in _doc.Lines)
            {
                if (string.IsNullOrWhiteSpace(l.Text)) continue;
                if (!l.TimestampMs.HasValue || l.IsAutoTimed)
                {
                    allConfirmed = false;
                    break;
                }
            }

            bool clearExisting = false;
            if (allConfirmed)
            {
                var res = MessageBox.Show(
                    this,
                    "All lines already have confirmed timestamps. Clear them and run a fresh Whisper AI Auto-Sync? (You can Undo with Ctrl+Z.)",
                    "Whisper AI Auto-Sync",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (res != DialogResult.Yes) return;
                clearExisting = true;
            }

            CancelBeatDetection();
            int dur = IsEditingNowPlayingTrack() ? _mbApi.NowPlaying_GetDuration() : _currentDurMs;

            // Instant re-alignment if we already cached the full-song Whisper transcription for this track & model!
            if (_cachedWhisperWords != null &&
                _cachedWhisperWords.Count > 0 &&
                _cachedWhisperIsFullSong &&
                string.Equals(_cachedWhisperFileUrl, targetUrl, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_cachedWhisperModel, modelName, StringComparison.OrdinalIgnoreCase))
            {
                ApplyWhisperWords(_cachedWhisperWords, dur, clearExisting, fromCache: true);
                return;
            }

            // Compute untimed audio ranges if confirmed anchors exist, so Whisper skips already-confirmed regions.
            string rangesArg = null;
            bool isFullSongRun = true;
            if (!clearExisting && dur > 2000)
            {
                rangesArg = BuildUntimedRangesArg(dur, out long untimedMs);
                if (!string.IsNullOrEmpty(rangesArg) && untimedMs < (long)(dur * 0.85))
                {
                    isFullSongRun = false;
                }
                else
                {
                    rangesArg = null;
                }
            }

            // Build a short lyric prompt from untimed lines so Whisper locks onto language & vocabulary.
            var promptSb = new StringBuilder();
            foreach (var l in _doc.Lines)
            {
                bool isUntimed = clearExisting || !l.TimestampMs.HasValue || l.IsAutoTimed;
                if (isUntimed && !string.IsNullOrWhiteSpace(l.Text))
                {
                    if (promptSb.Length > 0) promptSb.Append(' ');
                    promptSb.Append(l.Text.Trim());
                    if (promptSb.Length >= 240) break;
                }
            }
            string promptHint = promptSb.ToString();

            _beatCts = new CancellationTokenSource();
            var ct = _beatCts.Token;
            _beatProgressBar.Value = 0;
            _beatProgressBar.Visible = true;
            SetStatus(isFullSongRun
                ? $"Starting Whisper ({modelName}) AI sync..."
                : $"Starting Whisper ({modelName}) on untimed gaps only...");

            Task.Run(() =>
            {
                var words = new List<TimedWord>();
                string workerError = null;
                var stderrBuf = new StringBuilder();
                int exitCode = 0;
                string promptFile = null;

                try
                {
                    string args = $"\"{targetUrl}\" --model {modelName}";
                    if (!string.IsNullOrWhiteSpace(rangesArg))
                    {
                        args += $" --ranges \"{rangesArg}\"";
                    }
                    if (!string.IsNullOrWhiteSpace(promptHint))
                    {
                        promptFile = Path.Combine(Path.GetTempPath(), $"mb_ls_prompt_{Guid.NewGuid():N}.txt");
                        File.WriteAllText(promptFile, promptHint, Encoding.UTF8);
                        args += $" --prompt-file \"{promptFile}\"";
                    }

                    var psi = new ProcessStartInfo(workerExe, args)
                    {
                        WorkingDirectory = Path.GetDirectoryName(workerExe) ?? string.Empty,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };

                    string prog64 = Environment.GetEnvironmentVariable("ProgramW6432") ?? @"C:\Program Files";
                    string dotnet64 = Path.Combine(prog64, "dotnet");
                    if (Directory.Exists(dotnet64))
                    {
                        psi.EnvironmentVariables["DOTNET_ROOT"] = dotnet64;
                    }

                    var proc = Process.Start(psi);
                    _activeWorkerProcess = proc;
                    proc.ErrorDataReceived += (s, ev) =>
                    {
                        if (!string.IsNullOrEmpty(ev.Data))
                        {
                            lock (stderrBuf)
                            {
                                if (stderrBuf.Length < 1000) stderrBuf.AppendLine(ev.Data);
                            }
                        }
                    };
                    proc.BeginErrorReadLine();

                    string line;
                    while ((line = proc.StandardOutput.ReadLine()) != null)
                    {
                        if (ct.IsCancellationRequested) break;

                        if (line.StartsWith("PROGRESS "))
                        {
                            string rest = line.Substring(9);
                            int sp = rest.IndexOf(' ');
                            if (sp > 0 && int.TryParse(rest.Substring(0, sp), out int pct))
                            {
                                string msg = rest.Substring(sp + 1);
                                try
                                {
                                    BeginInvoke((Action)(() =>
                                    {
                                        if (ct.IsCancellationRequested || IsDisposed) return;
                                        _beatProgressBar.Value = Math.Max(0, Math.Min(100, pct));
                                        SetStatus(msg);
                                    }));
                                }
                                catch { }
                            }
                        }
                        else if (line.StartsWith("WORD "))
                        {
                            var parts = line.Substring(5).Split('\t');
                            if (parts.Length >= 3 &&
                                int.TryParse(parts[0], out int startMs) &&
                                int.TryParse(parts[1], out int endMs))
                            {
                                words.Add(new TimedWord(parts[2], startMs, endMs));
                            }
                        }
                        else if (line.StartsWith("ERROR "))
                        {
                            workerError = line.Substring(6);
                        }
                    }

                    if (!ct.IsCancellationRequested)
                    {
                        proc.WaitForExit();
                        exitCode = proc.ExitCode;
                    }
                    else
                    {
                        try { if (!proc.HasExited) proc.Kill(); } catch { }
                    }

                    if (_activeWorkerProcess == proc)
                        _activeWorkerProcess = null;
                    proc.Dispose();

                    if (string.IsNullOrEmpty(workerError) && (exitCode != 0 || (words.Count == 0 && stderrBuf.Length > 0)))
                    {
                        string errText;
                        lock (stderrBuf) { errText = stderrBuf.ToString().Trim(); }
                        workerError = string.IsNullOrEmpty(errText)
                            ? $"Worker exited with code {exitCode}."
                            : errText.Replace("\r\n", " | ").Replace("\n", " | ");
                    }
                }
                catch (Exception ex)
                {
                    workerError = ex.Message;
                }
                finally
                {
                    if (!string.IsNullOrEmpty(promptFile))
                    {
                        try { File.Delete(promptFile); } catch { }
                    }
                }

                if (ct.IsCancellationRequested || IsDisposed) return;

                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (ct.IsCancellationRequested || IsDisposed) return;
                        _beatProgressBar.Visible = false;
                        _beatProgressBar.Value = 0;

                        if (!string.Equals(_currentFileUrl, targetUrl, StringComparison.OrdinalIgnoreCase))
                            return;

                        if (!string.IsNullOrEmpty(workerError))
                        {
                            SetStatus("Whisper AI sync failed: " + workerError);
                            return;
                        }

                        if (words.Count == 0)
                        {
                            SetStatus("Whisper did not recognize any sung words in the untimed region(s).");
                            return;
                        }

                        if (isFullSongRun)
                        {
                            _cachedWhisperWords = words;
                            _cachedWhisperFileUrl = targetUrl;
                            _cachedWhisperModel = modelName;
                            _cachedWhisperIsFullSong = true;
                        }

                        ApplyWhisperWords(words, dur, clearExisting, fromCache: false);
                    }));
                }
                catch { }
            }, ct);
        }

        private void ApplyWhisperWords(List<TimedWord> words, int dur, bool clearExisting, bool fromCache)
        {
            _history.PushSnapshot(_doc);
            if (clearExisting)
            {
                for (int i = 0; i < _doc.Lines.Count; i++)
                {
                    _doc.Lines[i].TimestampMs = null;
                    _doc.Lines[i].IsAutoTimed = false;
                }
            }

            int effectiveDur = dur > 2000 ? dur : words[words.Count - 1].EndMs + 3000;
            var res = WordToLineAligner.AlignWithDetails(_doc, words, effectiveDur);
            if (res.TotalSynced == 0)
            {
                _doc = _history.Undo(_doc);
                SetStatus("Whisper AI sync did not update any lines.");
                return;
            }

            MarkDirty();
            RefreshGrid(0);
            string cacheTag = fromCache ? " (instant from cache)" : "";
            SetStatus($"Whisper AI synced {res.TotalSynced} line(s) ({res.MatchedLines} matched, {res.InterpolatedLines} interpolated){cacheTag}. Hover Time for details.");
        }

        private bool HasUntimedNonEmptyLine(int fromInclusive, int toExclusive)
        {
            for (int i = Math.Max(0, fromInclusive); i < Math.Min(_doc.Lines.Count, toExclusive); i++)
            {
                if (!string.IsNullOrWhiteSpace(_doc.Lines[i].Text) &&
                    (!_doc.Lines[i].TimestampMs.HasValue || _doc.Lines[i].IsAutoTimed))
                {
                    return true;
                }
            }
            return false;
        }

        private string BuildUntimedRangesArg(int durMs, out long totalUntimedMs)
        {
            totalUntimedMs = 0;
            var anchors = new List<int>();
            for (int i = 0; i < _doc.Lines.Count; i++)
            {
                if (_doc.Lines[i].TimestampMs.HasValue && !_doc.Lines[i].IsAutoTimed)
                    anchors.Add(i);
            }

            if (anchors.Count == 0) return null;

            var parts = new List<string>();
            int first = anchors[0];
            if (first > 0 && HasUntimedNonEmptyLine(0, first))
            {
                int endMs = _doc.Lines[first].TimestampMs.Value;
                if (endMs > 500)
                {
                    parts.Add($"0-{endMs}");
                    totalUntimedMs += endMs;
                }
            }

            for (int a = 0; a < anchors.Count - 1; a++)
            {
                int sIdx = anchors[a];
                int eIdx = anchors[a + 1];
                if (eIdx - sIdx >= 2 && HasUntimedNonEmptyLine(sIdx + 1, eIdx))
                {
                    int sMs = _doc.Lines[sIdx].TimestampMs.Value;
                    int eMs = _doc.Lines[eIdx].TimestampMs.Value;
                    if (eMs > sMs + 300)
                    {
                        parts.Add($"{sMs}-{eMs}");
                        totalUntimedMs += (eMs - sMs);
                    }
                }
            }

            int last = anchors[anchors.Count - 1];
            if (last < _doc.Lines.Count - 1 && HasUntimedNonEmptyLine(last + 1, _doc.Lines.Count))
            {
                int sMs = _doc.Lines[last].TimestampMs.Value;
                if (durMs > sMs + 500)
                {
                    parts.Add($"{sMs}-{durMs}");
                    totalUntimedMs += (durMs - sMs);
                }
            }

            return parts.Count > 0 ? string.Join(",", parts) : null;
        }

        private void StartWaveformAutoSync()
        {
            if (_doc.Lines.Count == 0)
            {
                SetStatus("No lyrics loaded to auto-sync.");
                return;
            }

            string targetUrl = _currentFileUrl;
            if (string.IsNullOrEmpty(targetUrl) || !File.Exists(targetUrl))
            {
                SetStatus("Waveform Auto-Sync requires a local audio file.");
                return;
            }

            bool allConfirmed = true;
            foreach (var l in _doc.Lines)
            {
                if (string.IsNullOrWhiteSpace(l.Text)) continue;
                if (!l.TimestampMs.HasValue || l.IsAutoTimed)
                {
                    allConfirmed = false;
                    break;
                }
            }

            bool clearExisting = false;
            if (allConfirmed)
            {
                var res = MessageBox.Show(
                    this,
                    "All lines already have confirmed timestamps. Clear them and run a fresh waveform Auto-Sync? (You can Undo with Ctrl+Z.)",
                    "Waveform Auto-Sync",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (res != DialogResult.Yes) return;
                clearExisting = true;
            }

            // If we already decoded this track's audio, apply immediately!
            if (string.Equals(_audioAnalysisFileUrl, targetUrl, StringComparison.OrdinalIgnoreCase) && _audioAnalysis != null)
            {
                ApplyWaveformAutoSync(_audioAnalysis, clearExisting);
                return;
            }

            CancelBeatDetection();
            int dur = IsEditingNowPlayingTrack() ? _mbApi.NowPlaying_GetDuration() : _currentDurMs;

            _beatCts = new CancellationTokenSource();
            var ct = _beatCts.Token;
            _beatProgressBar.Value = 0;
            _beatProgressBar.Visible = true;
            SetStatus("Analyzing vocal waveform for Auto-Sync... 0%");

            Task.Run(() =>
            {
                var analysis = MediaFoundationAudioReader.ExtractAnalysis(
                    targetUrl,
                    dur,
                    pct =>
                    {
                        if (ct.IsCancellationRequested || IsDisposed) return;
                        try
                        {
                            BeginInvoke((Action)(() =>
                            {
                                if (ct.IsCancellationRequested || IsDisposed) return;
                                _beatProgressBar.Value = Math.Max(0, Math.Min(100, pct));
                                SetStatus($"Analyzing vocal waveform for Auto-Sync... {pct}%");
                            }));
                        }
                        catch { }
                    },
                    ct);

                if (ct.IsCancellationRequested || IsDisposed) return;

                BeatTrackResult beats = (analysis != null)
                    ? BeatDetector.DetectFromSoundGraph(analysis.BassEnvelope, analysis.DurationMs)
                    : BeatTrackResult.Empty;

                if (ct.IsCancellationRequested || IsDisposed) return;

                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        if (ct.IsCancellationRequested || IsDisposed) return;
                        _beatProgressBar.Visible = false;
                        _beatProgressBar.Value = 0;

                        if (!string.Equals(_currentFileUrl, targetUrl, StringComparison.OrdinalIgnoreCase))
                            return;

                        if (analysis == null)
                        {
                            SetStatus("Could not decode audio for Waveform Auto-Sync.");
                            return;
                        }

                        _audioAnalysis = analysis;
                        _audioAnalysisFileUrl = targetUrl;
                        if (beats.HasBeats)
                        {
                            _beats = beats;
                            _beatsFileUrl = targetUrl;
                        }

                        ApplyWaveformAutoSync(analysis, clearExisting);
                    }));
                }
                catch { }
            }, ct);
        }

        private void ClearAutoTimings()
        {
            int count = 0;
            for (int i = 0; i < _doc.Lines.Count; i++)
            {
                if (_doc.Lines[i].IsAutoTimed) count++;
            }

            if (count == 0)
            {
                SetStatus("No auto-timed lines to clear.");
                return;
            }

            _history.PushSnapshot(_doc);
            for (int i = 0; i < _doc.Lines.Count; i++)
            {
                if (_doc.Lines[i].IsAutoTimed)
                {
                    _doc.Lines[i].TimestampMs = null;
                    _doc.Lines[i].IsAutoTimed = false;
                }
            }

            MarkDirty();
            RefreshGrid(GetPrimarySelectedRow());
            SetStatus($"Cleared {count} auto-timed line(s) (confirmed anchors kept).");
        }

        private void ApplyWaveformAutoSync(AudioAnalysisData analysis, bool clearExisting)
        {
            _history.PushSnapshot(_doc);
            if (clearExisting)
            {
                for (int i = 0; i < _doc.Lines.Count; i++)
                {
                    _doc.Lines[i].TimestampMs = null;
                    _doc.Lines[i].IsAutoTimed = false;
                }
            }

            BeatTrackResult beatsToUse = (string.Equals(_beatsFileUrl, _currentFileUrl, StringComparison.OrdinalIgnoreCase) && _beats.HasBeats)
                ? _beats
                : BeatDetector.DetectFromSoundGraph(analysis.BassEnvelope, analysis.DurationMs);

            var result = WaveformAutoSyncer.AutoSync(_doc, analysis, beatsToUse);
            if (result.LinesSynced == 0)
            {
                _doc = _history.Undo(_doc);
                SetStatus("Auto-Sync did not find any untimed lines to sync.");
                return;
            }

            MarkDirty();
            RefreshGrid(0);
            string anchorNote = result.AnchorsPreserved > 0 ? $" (kept {result.AnchorsPreserved} anchor(s))" : "";
            SetStatus($"Auto-synced {result.LinesSynced} line(s){anchorNote}. Use Ctrl+Z to undo or « ‹ › » to fine-tune.");
        }

        private void SetStatus(string message)
        {
            _statusLabel.Text = message;
        }
    }
}
