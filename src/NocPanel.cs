using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace NocOltPanel
{
    public class OltEntry
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string Host { get; set; }
        public int Port { get; set; }
        public string Protocol { get; set; }
        public string User { get; set; }
        public string ProtectedPass { get; set; }
        public string HostKey { get; set; }
        public bool InBandAuth { get; set; }
        public string Url { get; set; }
        public string Note { get; set; }
        public string Group { get; set; }
    }

    public class SavedCommand
    {
        public string Group { get; set; }
        public string Label { get; set; }
        public string Command { get; set; }
    }

    static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(18, 22, 28);
        public static readonly Color Surface = Color.FromArgb(26, 32, 41);
        public static readonly Color GridBg = Color.FromArgb(21, 26, 34);
        public static readonly Color GridAlt = Color.FromArgb(24, 30, 39);
        public static readonly Color Selection = Color.FromArgb(35, 78, 112);
        public static readonly Color Border = Color.FromArgb(48, 59, 74);
        public static readonly Color Text = Color.FromArgb(230, 237, 243);
        public static readonly Color Muted = Color.FromArgb(139, 148, 158);
        public static readonly Color Accent = Color.FromArgb(0, 180, 216);
        public static readonly Color Green = Color.FromArgb(34, 197, 94);
        public static readonly Color Red = Color.FromArgb(239, 68, 68);
        public static readonly Color Yellow = Color.FromArgb(245, 158, 11);
        public static readonly Font UiFont = new Font("Segoe UI", 9.5f);
        public static readonly Font UiBold = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        public static readonly Font TitleFont = new Font("Segoe UI", 11.5f, FontStyle.Bold);
        public static readonly Font MonoFont = new Font("Consolas", 9.5f);

        public static void EnableDoubleBuffer(Control c)
        {
            typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(c, true, null);
        }

        public static Button MakeButton(string text, Color back, Color fore, int width)
        {
            var b = new Button
            {
                Text = text,
                BackColor = back,
                ForeColor = fore,
                FlatStyle = FlatStyle.Flat,
                Font = UiBold,
                Width = width,
                Height = 32,
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderColor = Border;
            b.FlatAppearance.BorderSize = 1;
            return b;
        }
    }

    public class MainForm : Form
    {
        private readonly string _baseDir;
        private readonly string _oltsPath;
        private readonly string _cmdsPath;
        private readonly string _connectExe;

        private List<OltEntry> _olts = new List<OltEntry>();
        private List<OltEntry> _rowMap = new List<OltEntry>(); // null = section header row
        private List<SavedCommand> _cmds = new List<SavedCommand>();
        private readonly Dictionary<int, string> _statusText = new Dictionary<int, string>();
        private readonly Dictionary<int, Color> _statusColor = new Dictionary<int, Color>();

        private TextBox _txtSearch;
        private ComboBox _cmbProto;
        private string _regionFilter = "ALL";
        private Button _btnRegAll, _btnRegA, _btnRegB;
        private CheckBox _chkTopMost;
        private CheckBox _chkAutoRefresh;
        private System.Windows.Forms.Timer _autoTimer;
        private Button _btnRefreshStatus;
        private DataGridView _gridOlts;
        private DataGridView _gridCmds;
        private Label _lblFooter;
        private bool _checkingStatus = false;

        public MainForm()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            _baseDir = Directory.GetParent(exeDir.TrimEnd('\\')).FullName;
            _oltsPath = Path.Combine(_baseDir, "config", "olts.json");
            _cmdsPath = Path.Combine(_baseDir, "config", "commands.json");
            _connectExe = Path.Combine(_baseDir, "bin", "olt-connect.exe");

            Text = "NOC OLT Panel — Fast GPON Access & Command History";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.UiFont;
            Size = new Size(1220, 680);
            MinimumSize = new Size(940, 520);
            StartPosition = FormStartPosition.CenterScreen;

            BuildUi();
            LoadData();
            RefreshOltGrid();
            RefreshCmdGrid();

            Shown += (s, e) =>
            {
                RunStatusCheckAsync();
                _autoTimer = new System.Windows.Forms.Timer { Interval = 30000 };
                _autoTimer.Tick += (ts, te) => { if (_chkAutoRefresh.Checked && !_checkingStatus) RunStatusCheckAsync(); };
                _autoTimer.Start();
            };
            FormClosing += (s, e) => { if (_autoTimer != null) { _autoTimer.Stop(); _autoTimer.Dispose(); } };
        }

        private void BuildUi()
        {
            // Header bar
            var header = new Panel { Dock = DockStyle.Top, Height = 52, BackColor = Theme.Surface, Padding = new Padding(12, 10, 12, 8) };
            var lblTitle = new Label
            {
                Text = "NOC OLT PANEL",
                Font = Theme.TitleFont,
                ForeColor = Theme.Accent,
                AutoSize = true,
                Location = new Point(12, 14)
            };
            var lblSub = new Label
            {
                Text = "Fast Auto-Login (0.4-3.0s)  •  Anti-60s ZTE Keepalive  •  Up-Arrow Command History",
                ForeColor = Theme.Muted,
                AutoSize = true,
                Location = new Point(165, 17)
            };
            _chkTopMost = new CheckBox
            {
                Text = "Always on top",
                ForeColor = Theme.Text,
                AutoSize = true,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Location = new Point(header.Width - 135, 16)
            };
            _chkTopMost.CheckedChanged += (s, e) => { TopMost = _chkTopMost.Checked; };

            header.Controls.Add(lblTitle);
            header.Controls.Add(lblSub);
            header.Controls.Add(_chkTopMost);

            // Footer status bar
            var footer = new Panel { Dock = DockStyle.Bottom, Height = 28, BackColor = Theme.Surface, Padding = new Padding(10, 5, 10, 4) };
            _lblFooter = new Label
            {
                Text = "Ready. Double-click or press Enter on an OLT to connect. In terminal: Up Arrow autocompletes commands | F2 toggles history | F5 reloads commands.",
                ForeColor = Theme.Muted,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft
            };
            footer.Controls.Add(_lblFooter);

            // Split container (Left = OLTs, Right = Saved Commands)
            var split = new SplitContainer
            {
                Size = new Size(1180, 580),
                Dock = DockStyle.Fill,
                BackColor = Theme.Border,
                SplitterWidth = 4
            };
            split.Panel1.BackColor = Theme.Bg;
            split.Panel2.BackColor = Theme.Bg;
            split.Panel1.Padding = new Padding(10);
            split.Panel2.Padding = new Padding(10);

            // === LEFT PANEL: OLTs ===
            var leftTop = new Panel { Dock = DockStyle.Top, Height = 74, BackColor = Theme.Bg };
            var lblSearchHint = new Label { Text = "Search:", ForeColor = Theme.Muted, AutoSize = true, Location = new Point(0, 9) };
            _txtSearch = new TextBox
            {
                BackColor = Theme.GridBg,
                ForeColor = Theme.Text,
                BorderStyle = BorderStyle.FixedSingle,
                Font = Theme.UiFont,
                Width = 230,
                Location = new Point(54, 6)
            };
            _txtSearch.TextChanged += (s, e) => RefreshOltGrid();
            _txtSearch.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    ConnectSelectedOlt();
                }
                else if (e.KeyCode == Keys.Down && _gridOlts.Rows.Count > 0)
                {
                    _gridOlts.Focus();
                }
            };

            _cmbProto = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Theme.GridBg,
                ForeColor = Theme.Text,
                FlatStyle = FlatStyle.Flat,
                Width = 90,
                Location = new Point(292, 6)
            };
            _cmbProto.Items.AddRange(new object[] { "All", "SSH", "TELNET", "WEB", "AUTO" });
            _cmbProto.SelectedIndex = 0;
            _cmbProto.SelectedIndexChanged += (s, e) => RefreshOltGrid();

            _btnRefreshStatus = Theme.MakeButton("Check Status", Theme.Surface, Theme.Accent, 130);
            _btnRefreshStatus.Height = 27;
            _btnRefreshStatus.Location = new Point(390, 4);
            _btnRefreshStatus.Click += (s, e) => RunStatusCheckAsync();

            _chkAutoRefresh = new CheckBox
            {
                Text = "Auto 30s",
                Checked = true,
                ForeColor = Theme.Green,
                AutoSize = true,
                Location = new Point(528, 9)
            };
            _chkAutoRefresh.CheckedChanged += (s, e) =>
            {
                _chkAutoRefresh.ForeColor = _chkAutoRefresh.Checked ? Theme.Green : Theme.Muted;
                if (_chkAutoRefresh.Checked) RunStatusCheckAsync();
            };

            // Region quick-filter tabs (Row 2)
            _btnRegAll = Theme.MakeButton("All", Theme.Accent, Color.Black, 100);
            _btnRegAll.Height = 28;
            _btnRegAll.Location = new Point(0, 40);
            _btnRegAll.Click += (s, e) => SetRegionFilter("ALL");

            _btnRegA = Theme.MakeButton("REGION A", Theme.Surface, Color.FromArgb(56, 189, 248), 130);
            _btnRegA.Height = 28;
            _btnRegA.Location = new Point(106, 40);
            _btnRegA.Click += (s, e) => SetRegionFilter("REGION_A");

            _btnRegB = Theme.MakeButton("REGION B", Theme.Surface, Color.FromArgb(248, 113, 113), 145);
            _btnRegB.Height = 28;
            _btnRegB.Location = new Point(242, 40);
            _btnRegB.Click += (s, e) => SetRegionFilter("REGION_B");

            leftTop.Controls.AddRange(new Control[] { lblSearchHint, _txtSearch, _cmbProto, _btnRefreshStatus, _chkAutoRefresh, _btnRegAll, _btnRegA, _btnRegB });

            _gridOlts = CreateStyledGrid();
            _gridOlts.Columns.Add(new DataGridViewTextBoxColumn { Name = "Id", HeaderText = "#", Width = 34 });
            _gridOlts.Columns.Add(new DataGridViewTextBoxColumn { Name = "Status", HeaderText = "Status", Width = 78 });
            _gridOlts.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = "OLT Name", Width = 195 });
            _gridOlts.Columns.Add(new DataGridViewTextBoxColumn { Name = "Host", HeaderText = "Host / IP", Width = 128 });
            _gridOlts.Columns.Add(new DataGridViewTextBoxColumn { Name = "Proto", HeaderText = "Proto", Width = 62 });
            _gridOlts.Columns.Add(new DataGridViewTextBoxColumn { Name = "User", HeaderText = "User", Width = 74 });
            _gridOlts.Columns.Add(new DataGridViewTextBoxColumn { Name = "Note", HeaderText = "Notes", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
            _gridOlts.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0) ConnectSelectedOlt(); };
            _gridOlts.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; ConnectSelectedOlt(); }
            };

            var leftBottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, BackColor = Theme.Bg, Padding = new Padding(0, 8, 0, 0) };
            var btnConnect = Theme.MakeButton("▶  Connect OLT", Color.FromArgb(22, 130, 68), Color.White, 155);
            btnConnect.Click += (s, e) => ConnectSelectedOlt();
            var btnEditOlt = Theme.MakeButton("Edit OLT / Creds", Theme.Surface, Theme.Text, 145);
            btnEditOlt.Click += (s, e) => EditSelectedOlt();
            var btnAddOlt = Theme.MakeButton("+ New OLT", Theme.Surface, Theme.Accent, 115);
            btnAddOlt.Click += (s, e) => AddNewOlt();
            leftBottom.Controls.AddRange(new Control[] { btnConnect, btnEditOlt, btnAddOlt });

            split.Panel1.Controls.Add(_gridOlts);
            split.Panel1.Controls.Add(leftTop);
            split.Panel1.Controls.Add(leftBottom);

            // === RIGHT PANEL: Saved Commands (Up Arrow) ===
            var rightTop = new Panel { Dock = DockStyle.Top, Height = 56, BackColor = Theme.Bg };
            var lblCmdTitle = new Label
            {
                Text = "SAVED COMMANDS (Up Arrow in Terminal)",
                Font = Theme.UiBold,
                ForeColor = Theme.Accent,
                AutoSize = true,
                Location = new Point(0, 2)
            };
            var lblCmdHelp = new Label
            {
                Text = "Inside any OLT session, press Up Arrow to autocomplete without executing (or type prefix + Up).\nAfter editing here, press F5 in an open terminal to hot-reload commands.",
                ForeColor = Theme.Muted,
                Font = new Font("Segoe UI", 8.3f),
                AutoSize = true,
                Location = new Point(0, 22)
            };
            rightTop.Controls.Add(lblCmdTitle);
            rightTop.Controls.Add(lblCmdHelp);

            _gridCmds = CreateStyledGrid();
            _gridCmds.Columns.Add(new DataGridViewTextBoxColumn { Name = "Group", HeaderText = "Vendor", Width = 74 });
            _gridCmds.Columns.Add(new DataGridViewTextBoxColumn { Name = "Command", HeaderText = "CLI Command", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
            _gridCmds.Columns.Add(new DataGridViewTextBoxColumn { Name = "Label", HeaderText = "Description", Width = 145 });
            _gridCmds.Columns["Command"].DefaultCellStyle.Font = Theme.MonoFont;
            _gridCmds.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0) EditSelectedCommand(); };

            var rightBottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, BackColor = Theme.Bg, Padding = new Padding(0, 8, 0, 0) };
            var btnAddCmd = Theme.MakeButton("+ Command", Color.FromArgb(0, 120, 155), Color.White, 102);
            btnAddCmd.Click += (s, e) => AddCommand();
            var btnEditCmd = Theme.MakeButton("Edit", Theme.Surface, Theme.Text, 68);
            btnEditCmd.Click += (s, e) => EditSelectedCommand();
            var btnUpCmd = Theme.MakeButton("↑", Theme.Surface, Theme.Text, 34);
            btnUpCmd.Click += (s, e) => MoveSelectedCommand(-1);
            var btnDnCmd = Theme.MakeButton("↓", Theme.Surface, Theme.Text, 34);
            btnDnCmd.Click += (s, e) => MoveSelectedCommand(+1);
            var btnCopyCmd = Theme.MakeButton("Copy", Theme.Surface, Theme.Accent, 68);
            btnCopyCmd.Click += (s, e) => CopySelectedCommand();
            var btnDelCmd = Theme.MakeButton("Delete", Theme.Surface, Theme.Red, 68);
            btnDelCmd.Click += (s, e) => DeleteSelectedCommand();
            rightBottom.Controls.AddRange(new Control[] { btnAddCmd, btnEditCmd, btnUpCmd, btnDnCmd, btnCopyCmd, btnDelCmd });

            split.Panel2.Controls.Add(_gridCmds);
            split.Panel2.Controls.Add(rightTop);
            split.Panel2.Controls.Add(rightBottom);

            Controls.Add(split);
            Controls.Add(header);
            Controls.Add(footer);

            Load += (s, e) =>
            {
                try
                {
                    split.Panel1MinSize = 460;
                    split.Panel2MinSize = 300;
                    split.SplitterDistance = (int)(split.Width * 0.62);
                }
                catch { }
            };
        }

        private DataGridView CreateStyledGrid()
        {
            var g = new DataGridView
            {
                Dock = DockStyle.Fill,
                BackgroundColor = Theme.GridBg,
                BorderStyle = BorderStyle.FixedSingle,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                GridColor = Color.FromArgb(36, 44, 56),
                RowHeadersVisible = false,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                MultiSelect = false,
                ReadOnly = true,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                EnableHeadersVisualStyles = false,
                Font = Theme.UiFont
            };
            g.ColumnHeadersDefaultCellStyle.BackColor = Theme.Surface;
            g.ColumnHeadersDefaultCellStyle.ForeColor = Theme.Muted;
            g.ColumnHeadersDefaultCellStyle.Font = Theme.UiBold;
            g.ColumnHeadersDefaultCellStyle.SelectionBackColor = Theme.Surface;
            g.ColumnHeadersHeight = 30;
            g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
            g.DefaultCellStyle.BackColor = Theme.GridBg;
            g.DefaultCellStyle.ForeColor = Theme.Text;
            g.DefaultCellStyle.SelectionBackColor = Theme.Selection;
            g.DefaultCellStyle.SelectionForeColor = Color.White;
            g.AlternatingRowsDefaultCellStyle.BackColor = Theme.GridAlt;
            g.RowTemplate.Height = 27;
            Theme.EnableDoubleBuffer(g);
            return g;
        }

        private void LoadData()
        {
            var ser = new JavaScriptSerializer();
            if (File.Exists(_oltsPath))
                _olts = ser.Deserialize<List<OltEntry>>(File.ReadAllText(_oltsPath, Encoding.UTF8)) ?? new List<OltEntry>();
            if (File.Exists(_cmdsPath))
                _cmds = ser.Deserialize<List<SavedCommand>>(File.ReadAllText(_cmdsPath, Encoding.UTF8)) ?? new List<SavedCommand>();
        }

        private void SaveOlts()
        {
            var ser = new JavaScriptSerializer();
            File.WriteAllText(_oltsPath, FormatJson(ser.Serialize(_olts)), new UTF8Encoding(false));
        }

        private void SaveCommands()
        {
            var ser = new JavaScriptSerializer();
            File.WriteAllText(_cmdsPath, FormatJson(ser.Serialize(_cmds)), new UTF8Encoding(false));
        }

        private static string FormatJson(string json)
        {
            var sb = new StringBuilder();
            int indent = 0;
            bool inStr = false, esc = false;
            foreach (char ch in json)
            {
                if (inStr)
                {
                    sb.Append(ch);
                    if (esc) esc = false;
                    else if (ch == '\\') esc = true;
                    else if (ch == '"') inStr = false;
                }
                else
                {
                    if (ch == '"') { inStr = true; sb.Append(ch); }
                    else if (ch == '{' || ch == '[') { sb.Append(ch).Append("\r\n").Append(' ', (++indent) * 2); }
                    else if (ch == '}' || ch == ']') { sb.Append("\r\n").Append(' ', Math.Max(0, --indent) * 2).Append(ch); }
                    else if (ch == ',') { sb.Append(ch).Append("\r\n").Append(' ', indent * 2); }
                    else if (ch == ':') { sb.Append(": "); }
                    else if (!char.IsWhiteSpace(ch)) { sb.Append(ch); }
                }
            }
            return sb.ToString();
        }

        private void SetRegionFilter(string reg)
        {
            _regionFilter = reg;
            UpdateRegionButtons();
            RefreshOltGrid();
        }

        private void UpdateRegionButtons()
        {
            int regACount = 0, regBCount = 0;
            foreach (var o in _olts)
            {
                string g = (o.Group ?? "REGION_A").ToUpperInvariant();
                if (g.Contains("REGION_B")) regBCount++; else regACount++;
            }
            _btnRegAll.Text = "All (" + _olts.Count + ")";
            _btnRegA.Text = "REGION A (" + regACount + ")";
            _btnRegB.Text = "REGION B (" + regBCount + ")";

            _btnRegAll.BackColor = (_regionFilter == "ALL") ? Theme.Accent : Theme.Surface;
            _btnRegAll.ForeColor = (_regionFilter == "ALL") ? Color.Black : Theme.Text;

            _btnRegA.BackColor = (_regionFilter == "REGION_A") ? Color.FromArgb(14, 116, 144) : Theme.Surface;
            _btnRegA.ForeColor = (_regionFilter == "REGION_A") ? Color.White : Color.FromArgb(56, 189, 248);

            _btnRegB.BackColor = (_regionFilter == "REGION_B") ? Color.FromArgb(185, 28, 28) : Theme.Surface;
            _btnRegB.ForeColor = (_regionFilter == "REGION_B") ? Color.White : Color.FromArgb(248, 113, 113);
        }

        private void RefreshOltGrid()
        {
            UpdateRegionButtons();
            string q = (_txtSearch.Text ?? "").Trim();
            string pFilter = _cmbProto.SelectedItem != null ? _cmbProto.SelectedItem.ToString() : "All";

            int prevSelectedId = GetSelectedOlt() != null ? GetSelectedOlt().Id : -1;
            int prevScroll = _gridOlts.FirstDisplayedScrollingRowIndex;
            _rowMap = new List<OltEntry>();
            _gridOlts.Rows.Clear();

            var regAList = new List<OltEntry>();
            var regBList = new List<OltEntry>();
            var otherList = new List<OltEntry>();

            foreach (var o in _olts)
            {
                string reg = string.IsNullOrWhiteSpace(o.Group) ? "REGION_A" : o.Group.Trim().ToUpperInvariant();
                if (_regionFilter != "ALL" && reg != _regionFilter) continue;
                if (pFilter != "All" && !string.Equals(o.Protocol, pFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (q.Length > 0 &&
                    (o.Name == null || o.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) &&
                    (o.Host == null || o.Host.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) &&
                    (o.Note == null || o.Note.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) &&
                    reg.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 &&
                    o.Id.ToString() != q)
                    continue;

                if (reg == "REGION_A") regAList.Add(o);
                else if (reg == "REGION_B") regBList.Add(o);
                else otherList.Add(o);
            }

            Action<string, Color, Color, List<OltEntry>> addSection = (title, bgCol, fgCol, items) =>
            {
                if (items.Count == 0) return;
                int hIdx = _gridOlts.Rows.Add("", "", "▸  " + title + "  (" + items.Count + " OLTs)", "", "", "", "");
                _rowMap.Add(null);
                var hRow = _gridOlts.Rows[hIdx];
                hRow.DefaultCellStyle.BackColor = bgCol;
                hRow.DefaultCellStyle.SelectionBackColor = bgCol;
                hRow.DefaultCellStyle.ForeColor = fgCol;
                hRow.DefaultCellStyle.SelectionForeColor = fgCol;
                hRow.DefaultCellStyle.Font = Theme.UiBold;
                hRow.Height = 25;

                foreach (var o in items)
                {
                    _rowMap.Add(o);
                    string st = _statusText.ContainsKey(o.Id) ? _statusText[o.Id] : "...";
                    string dest = (o.Protocol == "WEB" && o.Port != 80 && o.Port > 0) ? (o.Host + ":" + o.Port) : o.Host;
                    int idx = _gridOlts.Rows.Add(o.Id.ToString("00"), st, o.Name, dest, o.Protocol, o.User, o.Note ?? "");

                    Color stCol = _statusColor.ContainsKey(o.Id) ? _statusColor[o.Id] : Theme.Muted;
                    _gridOlts.Rows[idx].Cells["Status"].Style.ForeColor = stCol;
                    _gridOlts.Rows[idx].Cells["Status"].Style.Font = Theme.UiBold;

                    Color pCol = Theme.Text;
                    if (o.Protocol == "SSH") pCol = Theme.Green;
                    else if (o.Protocol == "TELNET") pCol = Theme.Yellow;
                    else if (o.Protocol == "WEB") pCol = Theme.Accent;
                    else if (o.Protocol == "AUTO") pCol = Theme.Muted;
                    _gridOlts.Rows[idx].Cells["Proto"].Style.ForeColor = pCol;
                    _gridOlts.Rows[idx].Cells["Host"].Style.Font = Theme.MonoFont;

                    if (o.Id == prevSelectedId) _gridOlts.Rows[idx].Selected = true;
                }
            };

            addSection("REGION A", Color.FromArgb(18, 43, 62), Color.FromArgb(56, 189, 248), regAList);
            addSection("REGION B", Color.FromArgb(58, 22, 26), Color.FromArgb(248, 113, 113), regBList);
            addSection("OTHER", Theme.Surface, Theme.Muted, otherList);

            if (_gridOlts.SelectedRows.Count == 0 || GetSelectedOlt() == null)
            {
                for (int i = 0; i < _rowMap.Count; i++)
                {
                    if (_rowMap[i] != null) { _gridOlts.Rows[i].Selected = true; break; }
                }
            }
            if (prevScroll >= 0 && prevScroll < _gridOlts.Rows.Count)
            {
                try { _gridOlts.FirstDisplayedScrollingRowIndex = prevScroll; } catch { }
            }
        }

        private void RefreshCmdGrid(int selectIndex = -1)
        {
            _gridCmds.Rows.Clear();
            foreach (var c in _cmds)
            {
                int idx = _gridCmds.Rows.Add(c.Group ?? "ALL", c.Command ?? "", c.Label ?? "");
                Color gc = Theme.Accent;
                if (string.Equals(c.Group, "ZTE_C300", StringComparison.OrdinalIgnoreCase) || string.Equals(c.Group, "ZTE", StringComparison.OrdinalIgnoreCase)) gc = Theme.Green;
                else if (string.Equals(c.Group, "TITAN", StringComparison.OrdinalIgnoreCase)) gc = Color.FromArgb(168, 85, 247);
                else if (string.Equals(c.Group, "SOFTEL", StringComparison.OrdinalIgnoreCase)) gc = Theme.Yellow;
                _gridCmds.Rows[idx].Cells["Group"].Style.ForeColor = gc;
                _gridCmds.Rows[idx].Cells["Group"].Style.Font = Theme.UiBold;
            }
            if (selectIndex >= 0 && selectIndex < _gridCmds.Rows.Count)
                _gridCmds.Rows[selectIndex].Selected = true;
            else if (_gridCmds.Rows.Count > 0)
                _gridCmds.Rows[0].Selected = true;
        }

        private OltEntry GetSelectedOlt()
        {
            if (_gridOlts.SelectedRows.Count == 0) return null;
            int rowIdx = _gridOlts.SelectedRows[0].Index;
            if (rowIdx < 0 || rowIdx >= _rowMap.Count) return null;
            return _rowMap[rowIdx];
        }

        private void ConnectSelectedOlt()
        {
            var o = GetSelectedOlt();
            if (o == null) return;

            if (string.Equals(o.Protocol, "WEB", StringComparison.OrdinalIgnoreCase))
            {
                string url = !string.IsNullOrEmpty(o.Url) ? o.Url : ("http://" + o.Host + "/");
                string pass = Unprotect(o.ProtectedPass);
                try { if (!string.IsNullOrEmpty(pass)) Clipboard.SetText(pass); } catch { }
                try
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                    SetStatus(string.Format("[WEB] Opened {0} ({1}) — User: {2} | Password copied to clipboard (Ctrl+V)", o.Name, url, o.User), Theme.Accent);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Unable to open browser: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return;
            }

            if (!File.Exists(_connectExe))
            {
                MessageBox.Show("Executable not found: " + _connectExe, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = _connectExe,
                    Arguments = "connect " + o.Id,
                    UseShellExecute = true
                });
                SetStatus(string.Format("[OK] Launching terminal for {0} ({1}) [{2}]...", o.Name, o.Host, o.Protocol), Theme.Green);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to open session: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void RunStatusCheckAsync()
        {
            if (_checkingStatus) return;
            _checkingStatus = true;
            _btnRefreshStatus.Enabled = false;
            SetStatus("Checking ICMP ping and TCP ports across " + _olts.Count + " OLTs in parallel...", Theme.Accent);

            var snapshot = new List<OltEntry>(_olts);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int online = 0, offline = 0;
                var countdown = new CountdownEvent(snapshot.Count);
                foreach (var item in snapshot)
                {
                    var o = item;
                    ThreadPool.QueueUserWorkItem(__ =>
                    {
                        try
                        {
                            long ms = -1;
                            try
                            {
                                using (var ping = new Ping())
                                {
                                    var r = ping.Send(o.Host, 1200);
                                    if (r != null && r.Status == IPStatus.Success) ms = r.RoundtripTime;
                                }
                            }
                            catch { }

                            int p = o.Port > 0 ? o.Port : (o.Protocol == "TELNET" ? 23 : (o.Protocol == "WEB" ? 80 : 22));
                            bool open = ProbeTcp(o.Host, p, 1600);
                            if (!open && o.Protocol == "AUTO") open = ProbeTcp(o.Host, 23, 1400);

                            lock (_statusText)
                            {
                                if (open)
                                {
                                    _statusText[o.Id] = ms >= 0 ? ("● " + ms + "ms") : "● ON";
                                    _statusColor[o.Id] = Theme.Green;
                                    Interlocked.Increment(ref online);
                                }
                                else
                                {
                                    _statusText[o.Id] = "● OFF";
                                    _statusColor[o.Id] = Theme.Red;
                                    Interlocked.Increment(ref offline);
                                }
                            }
                        }
                        finally { countdown.Signal(); }
                    });
                }
                countdown.Wait(5000);
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        RefreshOltGrid();
                        _checkingStatus = false;
                        _btnRefreshStatus.Enabled = true;
                        SetStatus(string.Format("Status updated ({0:HH:mm:ss}): {1} ONLINE, {2} OFFLINE  |  Auto-refresh: {3}", DateTime.Now, online, offline, _chkAutoRefresh.Checked ? "every 30s" : "paused"), Theme.Muted);
                    }));
                }
                catch { }
            });
        }

        private static bool ProbeTcp(string host, int port, int timeoutMs)
        {
            try
            {
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect(host, port, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(timeoutMs, false) && c.Connected) { c.EndConnect(ar); return true; }
                }
            }
            catch { }
            return false;
        }

        private void EditSelectedOlt()
        {
            var o = GetSelectedOlt();
            if (o == null) return;
            using (var dlg = new OltEditDialog(o, false))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    SaveOlts();
                    RefreshOltGrid();
                    SetStatus("[OK] Saved configuration for " + o.Name + " (password encrypted with DPAPI).", Theme.Green);
                }
            }
        }

        private void AddNewOlt()
        {
            int nextId = 1;
            foreach (var x in _olts) if (x.Id >= nextId) nextId = x.Id + 1;
            var n = new OltEntry { Id = nextId, Name = "NEW_OLT", Host = "", Port = 22, Protocol = "SSH", User = "noc_admin", ProtectedPass = "", HostKey = "", Note = "", Group = (_regionFilter == "REGION_B" ? "REGION_B" : "REGION_A") };
            using (var dlg = new OltEditDialog(n, true))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    _olts.Add(n);
                    SaveOlts();
                    RefreshOltGrid();
                    SetStatus("[OK] Added new OLT: " + n.Name, Theme.Green);
                }
            }
        }

        private void AddCommand()
        {
            var c = new SavedCommand { Group = "ZTE", Label = "", Command = "" };
            using (var dlg = new CmdEditDialog(c, true))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    _cmds.Insert(0, c);
                    SaveCommands();
                    RefreshCmdGrid(0);
                    SetStatus("[OK] Added command to top of Up-Arrow history: " + c.Command, Theme.Green);
                }
            }
        }

        private void EditSelectedCommand()
        {
            if (_gridCmds.SelectedRows.Count == 0) return;
            int idx = _gridCmds.SelectedRows[0].Index;
            if (idx < 0 || idx >= _cmds.Count) return;
            using (var dlg = new CmdEditDialog(_cmds[idx], false))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    SaveCommands();
                    RefreshCmdGrid(idx);
                    SetStatus("[OK] Command updated (press F5 in open terminals to reload).", Theme.Green);
                }
            }
        }

        private void MoveSelectedCommand(int delta)
        {
            if (_gridCmds.SelectedRows.Count == 0) return;
            int idx = _gridCmds.SelectedRows[0].Index;
            int target = idx + delta;
            if (idx < 0 || target < 0 || target >= _cmds.Count) return;
            var item = _cmds[idx];
            _cmds.RemoveAt(idx);
            _cmds.Insert(target, item);
            SaveCommands();
            RefreshCmdGrid(target);
        }

        private void CopySelectedCommand()
        {
            if (_gridCmds.SelectedRows.Count == 0) return;
            int idx = _gridCmds.SelectedRows[0].Index;
            if (idx < 0 || idx >= _cmds.Count) return;
            try
            {
                Clipboard.SetText(_cmds[idx].Command);
                SetStatus("[OK] Command copied to clipboard: " + _cmds[idx].Command, Theme.Accent);
            }
            catch { }
        }

        private void DeleteSelectedCommand()
        {
            if (_gridCmds.SelectedRows.Count == 0) return;
            int idx = _gridCmds.SelectedRows[0].Index;
            if (idx < 0 || idx >= _cmds.Count) return;
            if (MessageBox.Show("Delete this command?\n\n" + _cmds[idx].Command, "Confirm", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                _cmds.RemoveAt(idx);
                SaveCommands();
                RefreshCmdGrid(Math.Min(idx, _cmds.Count - 1));
                SetStatus("[OK] Command deleted.", Theme.Yellow);
            }
        }

        private void SetStatus(string msg, Color color)
        {
            _lblFooter.Text = msg;
            _lblFooter.ForeColor = color;
        }

        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(enc);
        }

        public static string Unprotect(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return "";
            try
            {
                byte[] dec = ProtectedData.Unprotect(Convert.FromBase64String(b64), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(dec);
            }
            catch { return ""; }
        }
    }

    public class OltEditDialog : Form
    {
        private readonly OltEntry _olt;
        private TextBox _txtName, _txtHost, _txtPort, _txtUser, _txtPass, _txtUrl, _txtNote;
        private ComboBox _cmbProto, _cmbGroup;
        private CheckBox _chkInBand;

        public OltEditDialog(OltEntry olt, bool isNew)
        {
            _olt = olt;
            Text = isNew ? "Add New OLT" : ("Edit OLT #" + olt.Id.ToString("00"));
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.UiFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(460, 450);

            int y = 16;
            _txtName = AddField("OLT Name:", olt.Name ?? "", ref y);
            Controls.Add(new Label { Text = "Region / Group:", ForeColor = Theme.Muted, Location = new Point(18, y + 3), AutoSize = true });
            _cmbGroup = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Theme.GridBg, ForeColor = Theme.Text, Location = new Point(145, y), Width = 180 };
            _cmbGroup.Items.AddRange(new object[] { "REGION_A", "REGION_B" });
            _cmbGroup.SelectedItem = string.Equals(olt.Group, "REGION_B", StringComparison.OrdinalIgnoreCase) ? "REGION_B" : "REGION_A";
            Controls.Add(_cmbGroup);
            y += 34;
            _txtHost = AddField("IP / Host:", olt.Host ?? "", ref y);
            _cmbProto = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Theme.GridBg, ForeColor = Theme.Text, Location = new Point(145, y), Width = 120 };
            _cmbProto.Items.AddRange(new object[] { "SSH", "TELNET", "WEB", "AUTO" });
            _cmbProto.SelectedItem = olt.Protocol ?? "SSH";
            Controls.Add(new Label { Text = "Protocol:", ForeColor = Theme.Muted, Location = new Point(18, y + 3), AutoSize = true });
            Controls.Add(_cmbProto);
            Controls.Add(new Label { Text = "Port:", ForeColor = Theme.Muted, Location = new Point(280, y + 3), AutoSize = true });
            _txtPort = new TextBox { Text = olt.Port.ToString(), BackColor = Theme.GridBg, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Location = new Point(338, y), Width = 82 };
            Controls.Add(_txtPort);
            _cmbProto.SelectedIndexChanged += (s, e) =>
            {
                string pr = _cmbProto.SelectedItem.ToString();
                if (pr == "SSH") _txtPort.Text = "22";
                else if (pr == "TELNET") _txtPort.Text = "23";
                else if (pr == "WEB" && (_txtPort.Text == "22" || _txtPort.Text == "23")) _txtPort.Text = "80";
            };
            y += 36;

            _txtUser = AddField("Username:", olt.User ?? "", ref y);
            _txtPass = AddField("New Password:", "", ref y);
            _txtPass.UseSystemPasswordChar = true;
            Controls.Add(new Label { Text = "(Leave blank to keep existing DPAPI password)", ForeColor = Theme.Muted, Font = new Font("Segoe UI", 8f), Location = new Point(145, y - 10), AutoSize = true });
            y += 14;
            _txtUrl = AddField("URL (WEB only):", olt.Url ?? "", ref y);
            _txtNote = AddField("Notes:", olt.Note ?? "", ref y);

            _chkInBand = new CheckBox { Text = "In-Band authentication after SSH connect (e.g. Softel GCOM)", Checked = olt.InBandAuth, ForeColor = Theme.Muted, Location = new Point(18, y + 2), AutoSize = true };
            Controls.Add(_chkInBand);
            y += 34;

            var btnSave = Theme.MakeButton("Save", Color.FromArgb(22, 130, 68), Color.White, 110);
            btnSave.Location = new Point(195, y);
            btnSave.Click += (s, e) =>
            {
                if (string.IsNullOrWhiteSpace(_txtName.Text) || string.IsNullOrWhiteSpace(_txtHost.Text))
                {
                    MessageBox.Show("Name and IP/Host are required.", "Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                _olt.Name = _txtName.Text.Trim();
                _olt.Group = _cmbGroup.SelectedItem != null ? _cmbGroup.SelectedItem.ToString() : "REGION_A";
                _olt.Host = _txtHost.Text.Trim();
                _olt.Protocol = _cmbProto.SelectedItem.ToString();
                int p; if (int.TryParse(_txtPort.Text.Trim(), out p)) _olt.Port = p;
                _olt.User = _txtUser.Text.Trim();
                if (!string.IsNullOrEmpty(_txtPass.Text)) _olt.ProtectedPass = MainForm.Protect(_txtPass.Text);
                _olt.Url = _txtUrl.Text.Trim();
                _olt.Note = _txtNote.Text.Trim();
                _olt.InBandAuth = _chkInBand.Checked;
                DialogResult = DialogResult.OK;
                Close();
            };
            var btnCancel = Theme.MakeButton("Cancel", Theme.Surface, Theme.Text, 100);
            btnCancel.Location = new Point(315, y);
            btnCancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(btnSave);
            Controls.Add(btnCancel);
            AcceptButton = btnSave;
            CancelButton = btnCancel;
        }

        private TextBox AddField(string label, string val, ref int y)
        {
            Controls.Add(new Label { Text = label, ForeColor = Theme.Muted, Location = new Point(18, y + 3), AutoSize = true });
            var tb = new TextBox { Text = val, BackColor = Theme.GridBg, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Location = new Point(145, y), Width = 275 };
            Controls.Add(tb);
            y += 34;
            return tb;
        }
    }

    public class CmdEditDialog : Form
    {
        private readonly SavedCommand _cmd;
        private ComboBox _cmbGroup;
        private TextBox _txtCommand, _txtLabel;

        public CmdEditDialog(SavedCommand cmd, bool isNew)
        {
            _cmd = cmd;
            Text = isNew ? "Add Saved Command (Up Arrow)" : "Edit Command";
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.UiFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(490, 230);

            Controls.Add(new Label { Text = "Applies to:", ForeColor = Theme.Muted, Location = new Point(18, 22), AutoSize = true });
            _cmbGroup = new ComboBox { BackColor = Theme.GridBg, ForeColor = Theme.Text, Location = new Point(120, 18), Width = 140 };
            _cmbGroup.Items.AddRange(new object[] { "ZTE_C300", "TITAN", "ZTE", "SOFTEL", "ALL" });
            _cmbGroup.Text = string.IsNullOrEmpty(cmd.Group) ? "ZTE_C300" : cmd.Group;
            Controls.Add(_cmbGroup);
            Controls.Add(new Label { Text = "(ZTE_C300 / TITAN / ZTE / SOFTEL / ALL or IP)", ForeColor = Theme.Muted, Font = new Font("Segoe UI", 8f), Location = new Point(265, 22), AutoSize = true });

            Controls.Add(new Label { Text = "Command:", ForeColor = Theme.Muted, Location = new Point(18, 60), AutoSize = true });
            _txtCommand = new TextBox { Text = cmd.Command ?? "", BackColor = Theme.GridBg, ForeColor = Theme.Text, Font = Theme.MonoFont, BorderStyle = BorderStyle.FixedSingle, Location = new Point(120, 56), Width = 335 };
            Controls.Add(_txtCommand);

            Controls.Add(new Label { Text = "Description:", ForeColor = Theme.Muted, Location = new Point(18, 98), AutoSize = true });
            _txtLabel = new TextBox { Text = cmd.Label ?? "", BackColor = Theme.GridBg, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Location = new Point(120, 94), Width = 335 };
            Controls.Add(_txtLabel);

            var btnSave = Theme.MakeButton("Save", Color.FromArgb(0, 120, 155), Color.White, 110);
            btnSave.Location = new Point(235, 142);
            btnSave.Click += (s, e) =>
            {
                if (string.IsNullOrWhiteSpace(_txtCommand.Text))
                {
                    MessageBox.Show("Please enter a command.", "Validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                _cmd.Group = string.IsNullOrWhiteSpace(_cmbGroup.Text) ? "ALL" : _cmbGroup.Text.Trim();
                _cmd.Command = _txtCommand.Text;
                _cmd.Label = _txtLabel.Text.Trim();
                DialogResult = DialogResult.OK;
                Close();
            };
            var btnCancel = Theme.MakeButton("Cancel", Theme.Surface, Theme.Text, 100);
            btnCancel.Location = new Point(355, 142);
            btnCancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(btnSave);
            Controls.Add(btnCancel);
            AcceptButton = btnSave;
            CancelButton = btnCancel;
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to launch NOC OLT Panel:\n" + ex, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
