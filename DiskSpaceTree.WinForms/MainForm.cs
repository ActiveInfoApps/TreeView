using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using BrightIdeasSoftware;
using DiskSpaceTree.Data.Persistence;
using DiskSpaceTree.Models;
using DiskSpaceTree.Services;

namespace DiskSpaceTree.WinForms;

public partial class MainForm : Form
{
    private readonly DiskSpaceScanner _scanner;
    private CancellationTokenSource? _cancellationTokenSource;
    private bool _isBusy;
    private readonly ToolStripStatusLabel _statusPathLabel;
    private readonly ToolStripStatusLabel _statusCountLabel;
    private readonly ToolStripStatusLabel _statusDirsLabel;
    private readonly ToolStripStatusLabel _statusTotalSizeLabel;
    private readonly TreeListView _treeListView;
    private readonly DataGridView _topDirectoriesGrid;
    private FileSystemNode? _rootNode;
    private DateTime _scanStartedAt;
    private readonly ComboBox _driveComboBox;
    private readonly Button _scanButton;
    private readonly Button _cancelButton;
    private readonly Label _statusLabel;
    private readonly ProgressBar _progressBar;
    private readonly System.Windows.Forms.Timer _updateTimer;
    private readonly ConcurrentQueue<FileSystemNode> _treeUpdateQueue = new();
    private readonly TabControl _tabControl;
    private readonly TabPage _treeTabPage;
    private readonly TabPage _topDirectoriesTabPage;
    private readonly TabPage _sizeChangesTabPage;
    private readonly DataGridView _sizeChangesGrid;
    private readonly Label _scanNameLabel;
    private readonly ComboBox _currentExecCombo;
    private readonly ComboBox _previousExecCombo;
    private readonly ComboBox _topChangesCountCombo;
    private readonly TextBox _filterTextBox;
    private List<Data.Persistence.DirectoryChangeDto>? _loadedChanges;
    private List<Data.Persistence.ExecutionDto> _executions = [];
    private long _directoriesScannedCount;
    private string _topDirectoriesHash = string.Empty;
    private const int TopDirectoriesCount = 50;

    public MainForm()
    {
        OlvCompatibility.PatchVirtualListSizeField();
        _scanner = new DiskSpaceScanner(new FileSystemAccessor());

        Text = "Disk Space Tree";
        Size = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;

        var topPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 40
        };

        int x = 5;
        var label = new Label
        {
            Text = "Select a disk drive to scan:",
            AutoSize = true,
            Location = new Point(x, 10)
        };
        topPanel.Controls.Add(label);
        x += label.PreferredWidth + 10;

        _driveComboBox = new ComboBox
        {
            Width = 120,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(x, 6)
        };
        _driveComboBox.SelectedIndexChanged += DriveComboBox_SelectedIndexChanged;
        topPanel.Controls.Add(_driveComboBox);
        x += 130;

        _scanButton = new Button
        {
            Text = "Scan",
            Width = 75,
            Height = 23,
            Location = new Point(x, 6)
        };
        _scanButton.Click += ScanButton_Click;
        topPanel.Controls.Add(_scanButton);
        x += 80;

        _cancelButton = new Button
        {
            Text = "Stop",
            Width = 75,
            Height = 23,
            Enabled = false,
            Location = new Point(x, 6)
        };
        _cancelButton.Click += CancelButton_Click;
        topPanel.Controls.Add(_cancelButton);
        x += 80;

        _progressBar = new ProgressBar
        {
            Style = ProgressBarStyle.Marquee,
            Width = 100,
            Height = 23,
            Visible = false,
            Location = new Point(x, 6)
        };
        topPanel.Controls.Add(_progressBar);
        x += 110;

        _statusLabel = new Label
        {
            Text = "Select a drive and click Scan.",
            AutoSize = true,
            Location = new Point(x, 10)
        };
        topPanel.Controls.Add(_statusLabel);

        _treeListView = new TreeListView
        {
            Dock = DockStyle.Fill,
            FullRowSelect = true,
            HideSelection = false,
            ShowItemToolTips = true
        };

        _treeListView.Columns.Add(new OLVColumn
        {
            Text = "Name",
            Width = 300,
            AspectGetter = o => o is FileSystemNode n ? n.Name : null
        });
        _treeListView.Columns.Add(new OLVColumn
        {
            Text = "Size (KB)",
            Width = 110,
            TextAlign = HorizontalAlignment.Right,
            AspectToStringFormat = "{0:N0}",
            AspectGetter = o => o is FileSystemNode n ? n.SizeInKb : null
        });
        _treeListView.Columns.Add(new OLVColumn
        {
            Text = "Files",
            Width = 90,
            TextAlign = HorizontalAlignment.Right,
            AspectToStringFormat = "{0:N0}",
            AspectGetter = o => o is FileSystemNode n ? n.FileCount : null
        });
        _treeListView.Columns.Add(new OLVColumn
        {
            Text = "Path",
            Width = 340,
            FillsFreeSpace = true,
            AspectGetter = o => o is FileSystemNode n ? n.Path : null
        });

        // The renderer is only attached to a column by the TreeColumnRenderer
        // setter (which is a no-op while Columns is empty), so re-assign it now
        // that the columns exist — this gives column 0 the tree indent/arrows.
        _treeListView.TreeColumnRenderer = _treeListView.TreeColumnRenderer;
        _treeListView.CanExpandGetter = o => o is FileSystemNode n && n.Children.Count > 0;
        _treeListView.ChildrenGetter = o =>
        {
            if (o is not FileSystemNode n)
            {
                return null;
            }

            // Snapshot under the scanner's lock: scan workers mutate Children
            // (Add / ReplaceWith both hold SyncRoot) while the UI enumerates it.
            lock (n.SyncRoot)
            {
                return n.Children.ToList();
            }
        };
        _treeListView.CellToolTipGetter = (_, model) => model is FileSystemNode n ? n.Path : null;
        _treeListView.FormatRow += TreeListView_FormatRow;
        _treeListView.CellRightClick += TreeListView_CellRightClick;

        var contextMenu = new ContextMenuStrip();
        var openMenuItem = new ToolStripMenuItem("Open in Explorer");
        openMenuItem.Click += OpenInExplorer_Click;
        contextMenu.Items.Add(openMenuItem);
        _treeListView.ContextMenuStrip = contextMenu;

        var statusStrip = new StatusStrip { Dock = DockStyle.Bottom };
        _statusPathLabel = new ToolStripStatusLabel
        {
            Spring = true,
            TextAlign = ContentAlignment.MiddleLeft
        };
        _statusCountLabel = new ToolStripStatusLabel { Text = "Files: 0" };
        _statusDirsLabel = new ToolStripStatusLabel { Text = "Dirs: 0" };
        _statusTotalSizeLabel = new ToolStripStatusLabel { Text = "Total: 0 KB" };
        statusStrip.Items.Add(_statusPathLabel);
        statusStrip.Items.Add(_statusCountLabel);
        statusStrip.Items.Add(_statusDirsLabel);
        statusStrip.Items.Add(_statusTotalSizeLabel);

        _topDirectoriesGrid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            RowHeadersVisible = false,
            AutoGenerateColumns = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect
        };
        typeof(Control).GetProperty("DoubleBuffered",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(_topDirectoriesGrid, true);
        _topDirectoriesGrid.CellDoubleClick += TopDirectoriesGrid_CellDoubleClick;

        _topDirectoriesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Name",
            DataPropertyName = "Name",
            FillWeight = 30,
            ReadOnly = true
        });
        _topDirectoriesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Full Path",
            DataPropertyName = "Path",
            FillWeight = 45,
            ReadOnly = true
        });
        _topDirectoriesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Files",
            DataPropertyName = "DirectFileCount",
            FillWeight = 10,
            ReadOnly = true,
            DefaultCellStyle = { Format = "N0", Alignment = DataGridViewContentAlignment.MiddleRight }
        });
        _topDirectoriesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Total Size",
            DataPropertyName = "DirectSizeDisplay",
            FillWeight = 15,
            ReadOnly = true,
            DefaultCellStyle = { Alignment = DataGridViewContentAlignment.MiddleRight }
        });

        _treeTabPage = new TabPage("Tree View") { Dock = DockStyle.Fill };
        _treeTabPage.Controls.Add(_treeListView);

        _topDirectoriesTabPage = new TabPage($"Top {TopDirectoriesCount} Directories") { Dock = DockStyle.Fill };

        var topHintLabel = new Label
        {
            Text = "Double-click a row to open the directory in Explorer.",
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(5, 5, 5, 5),
            Font = new Font(Font.FontFamily, Font.Size, FontStyle.Bold)
        };
        _topDirectoriesTabPage.Controls.Add(_topDirectoriesGrid);
        _topDirectoriesTabPage.Controls.Add(topHintLabel);

        _sizeChangesGrid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            RowHeadersVisible = false,
            AutoGenerateColumns = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect
        };
        typeof(Control).GetProperty("DoubleBuffered",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(_sizeChangesGrid, true);
        _sizeChangesGrid.CellDoubleClick += SizeChangesGrid_CellDoubleClick;

        _sizeChangesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Name",
            DataPropertyName = "Name",
            FillWeight = 20,
            ReadOnly = true
        });
        _sizeChangesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Full Path",
            DataPropertyName = "Path",
            FillWeight = 30,
            ReadOnly = true
        });
        _sizeChangesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Prev Size",
            DataPropertyName = "PreviousSizeInKb",
            FillWeight = 10,
            ReadOnly = true,
            DefaultCellStyle = { Format = "N0", Alignment = DataGridViewContentAlignment.MiddleRight }
        });
        _sizeChangesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Prev Files",
            DataPropertyName = "PreviousFileCount",
            FillWeight = 10,
            ReadOnly = true,
            DefaultCellStyle = { Format = "N0", Alignment = DataGridViewContentAlignment.MiddleRight }
        });
        _sizeChangesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Current Size",
            DataPropertyName = "CurrentSizeInKb",
            FillWeight = 10,
            ReadOnly = true,
            DefaultCellStyle = { Format = "N0", Alignment = DataGridViewContentAlignment.MiddleRight }
        });
        _sizeChangesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Current Files",
            DataPropertyName = "CurrentFileCount",
            FillWeight = 10,
            ReadOnly = true,
            DefaultCellStyle = { Format = "N0", Alignment = DataGridViewContentAlignment.MiddleRight }
        });
        _sizeChangesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "Change (KB)",
            DataPropertyName = "SizeChangeInKb",
            FillWeight = 10,
            ReadOnly = true,
            DefaultCellStyle = { Format = "N0", Alignment = DataGridViewContentAlignment.MiddleRight }
        });

        _scanNameLabel = new Label
        {
            Dock = DockStyle.Top,
            Height = 20,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(5, 0, 0, 0),
            Font = new Font(Font.FontFamily, Font.Size, FontStyle.Bold)
        };

        _sizeChangesTabPage = new TabPage("Size Changes") { Dock = DockStyle.Fill };

        var sizeChangesTopPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 64
        };

        var currentExecLabel = new Label
        {
            Text = "Current:",
            AutoSize = true,
            Location = new Point(5, 10)
        };
        sizeChangesTopPanel.Controls.Add(currentExecLabel);

        _currentExecCombo = new ComboBox
        {
            Width = 250,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(60, 6)
        };
        _currentExecCombo.SelectedIndexChanged += ExecCombo_SelectedIndexChanged;
        sizeChangesTopPanel.Controls.Add(_currentExecCombo);

        var previousExecLabel = new Label
        {
            Text = "Compare to:",
            AutoSize = true,
            Location = new Point(330, 10)
        };
        sizeChangesTopPanel.Controls.Add(previousExecLabel);

        _previousExecCombo = new ComboBox
        {
            Width = 250,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(410, 6)
        };
        _previousExecCombo.SelectedIndexChanged += ExecCombo_SelectedIndexChanged;
        sizeChangesTopPanel.Controls.Add(_previousExecCombo);

        var reloadButton = new Button
        {
            Text = "Reload",
            Width = 75,
            Height = 23,
            Location = new Point(680, 6)
        };
        reloadButton.Click += (_, _) => RefreshSizeChangesGrid();
        sizeChangesTopPanel.Controls.Add(reloadButton);

        var showDbButton = new Button
        {
            Text = "Show Database",
            Width = 100,
            Height = 23,
            Location = new Point(760, 6)
        };
        showDbButton.Click += (_, _) =>
        {
            try
            {
                var dbDir = Path.Combine("C:", "TreeView", "Database");
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dbDir}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to open Explorer: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        sizeChangesTopPanel.Controls.Add(showDbButton);

        var topChangesCountLabel = new Label
        {
            Text = "Show top:",
            AutoSize = true,
            Location = new Point(5, 39)
        };
        sizeChangesTopPanel.Controls.Add(topChangesCountLabel);

        _topChangesCountCombo = new ComboBox
        {
            Width = 70,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(80, 35)
        };
        for (var n = 50; n <= 500; n += 50)
        {
            _topChangesCountCombo.Items.Add(n);
        }
        _topChangesCountCombo.SelectedIndex = 0;
        _topChangesCountCombo.SelectedIndexChanged += (_, _) => RefreshSizeChangesGrid();
        sizeChangesTopPanel.Controls.Add(_topChangesCountCombo);

        var filterLabel = new Label
        {
            Text = "Filter:",
            AutoSize = true,
            Location = new Point(170, 39)
        };
        sizeChangesTopPanel.Controls.Add(filterLabel);

        _filterTextBox = new TextBox
        {
            Width = 250,
            Location = new Point(220, 35)
        };
        _filterTextBox.TextChanged += (_, _) => ApplyChangesFilter();
        sizeChangesTopPanel.Controls.Add(_filterTextBox);

        var sizeChangesHintLabel = new Label
        {
            Text = "Double-click a row to open the directory in Explorer.",
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(5, 5, 5, 5),
            Font = new Font(Font.FontFamily, Font.Size, FontStyle.Bold)
        };
        _sizeChangesTabPage.Controls.Add(_sizeChangesGrid);
        _sizeChangesTabPage.Controls.Add(_scanNameLabel);
        _sizeChangesTabPage.Controls.Add(sizeChangesHintLabel);
        _sizeChangesTabPage.Controls.Add(sizeChangesTopPanel);

        _tabControl = new TabControl { Dock = DockStyle.Fill };
        _tabControl.TabPages.Add(_treeTabPage);
        _tabControl.TabPages.Add(_topDirectoriesTabPage);
        _tabControl.TabPages.Add(_sizeChangesTabPage);

        Controls.Add(_tabControl);
        Controls.Add(topPanel);
        Controls.Add(statusStrip);

        _updateTimer = new System.Windows.Forms.Timer { Interval = 100 };
        _updateTimer.Tick += UpdateTimer_Tick;
        _updateTimer.Start();

        LoadDrives();
        _ = LoadInitialSizeChangesAsync();
    }

    private async Task LoadInitialSizeChangesAsync()
    {
        try
        {
            var persistence = new ScanPersistenceService();
            var executions = await persistence.GetAllExecutionsAsync();
            if (executions.Count == 0)
                return;

            LoadExecutions(executions);
            if (executions.Count >= 2)
            {
                RefreshSizeChangesGrid();
            }
        }
        catch
        {
            // Non-fatal; tab stays empty.
        }
    }

    private void UpdateTimer_Tick(object? sender, EventArgs e)
    {
        ProcessTreeQueue();

        if (_rootNode != null)
        {
            _statusTotalSizeLabel.Text = $"Total: {_rootNode.DisplaySize}";
        }
    }

    private void ProcessTreeQueue()
    {
        if (_treeUpdateQueue.IsEmpty)
            return;

        // Expand the root as soon as its first children arrive.
        if (_rootNode is not null &&
            _rootNode.Children.Count > 0 &&
            !_treeListView.IsExpanded(_rootNode))
        {
            _treeListView.Expand(_rootNode);
        }

        // Dedupe: the same node can be enqueued many times per tick
        // (discovery, completion, and every ancestor size update).
        var models = new HashSet<FileSystemNode>();
        while (_treeUpdateQueue.TryDequeue(out var node))
        {
            models.Add(node);

            // RebuildChildren() is a no-op for a model the tree has no branch for
            // yet, so a brand-new child passed on its own would not show up.
            // Pass its parent as well: rebuilding the parent's children through the
            // ChildrenGetter is what makes the new child's row appear.
            if (node.Parent is not null)
            {
                models.Add(node.Parent);
            }
        }

        if (models.Count == 0)
            return;

        var list = new ArrayList();
        foreach (var model in models)
        {
            list.Add(model);
        }

        _treeListView.RefreshObjects(list);
    }

    private void LoadDrives()
    {
        _driveComboBox.Items.Clear();
        foreach (var drive in DiskSpaceScanner.GetDrives())
        {
            _driveComboBox.Items.Add(drive);
        }

        _driveComboBox.DisplayMember = "Name";
        if (_driveComboBox.Items.Count > 0)
        {
            _driveComboBox.SelectedIndex = 0;
        }

        UpdateStatusCount();
    }

    private async void ScanButton_Click(object? sender, EventArgs e)
    {
        if (_driveComboBox.SelectedItem is not FileSystemNode selectedDrive)
        {
            return;
        }

        // Create a fresh node for each scan so previous results do not accumulate.
        var driveNode = new FileSystemNode(selectedDrive.Name, selectedDrive.Path, selectedDrive.IsDirectory);
        _rootNode = driveNode;
        _directoriesScannedCount = 0;
        _topDirectoriesHash = string.Empty;

        _cancellationTokenSource = new CancellationTokenSource();
        IsBusy = true;

        _treeListView.Roots = null;
        _topDirectoriesGrid.DataSource = null;
        _sizeChangesGrid.DataSource = null;
        _loadedChanges = null;
        _currentExecCombo.DataSource = null;
        _previousExecCombo.DataSource = null;
        _statusPathLabel.Text = string.Empty;
        _statusCountLabel.Text = "Files: 0";
        _statusLabel.Text = "Scanning...";

        // Drain any stale items from a previous scan.
        while (_treeUpdateQueue.TryDequeue(out _)) { }

        // Present the scan root; it expands automatically once its first
        // children are discovered (see ProcessTreeQueue).
        _treeListView.Roots = new[] { driveNode };

        // Subscribe to scanner events — they enqueue nodes for the UI thread.
        _scanner.DirectoryDiscovered += Scanner_DirectoryDiscovered;
        _scanner.DirectoryCompleted += Scanner_DirectoryCompleted;
        _scanner.AncestorUpdated += Scanner_AncestorUpdated;

        var progress = new Progress<ScanStatus>(status =>
        {
            var folderPath = System.IO.Path.GetDirectoryName(status.CurrentFilePath) ?? status.CurrentFilePath;
            _statusPathLabel.Text = folderPath;
            _statusCountLabel.Text = $"Files: {status.FilesProcessed:N0}";

            if (status.Stage == ScanStage.ListingDirectories)
            {
                _statusDirsLabel.Text = $"Dirs found: {status.DirectoriesFound:N0}";
                _statusLabel.Text = "Scanning directories...";
            }
            else
            {
                _statusDirsLabel.Text = $"Dirs scanned: {status.DirectoriesScanned:N0} / {status.DirectoriesFound:N0}";
                _statusLabel.Text = "Scanning files...";
            }
        });

        try
        {
            // Run the scan on a thread-pool thread so the WinForms UI thread stays responsive.
            _scanStartedAt = DateTime.UtcNow;
            await Task.Run(() => _scanner.ScanDriveAsync(driveNode, progress, _cancellationTokenSource.Token), _cancellationTokenSource.Token);
            _statusLabel.Text = $"Scan complete. {driveNode.DisplaySize} total.";
        }
        catch (OperationCanceledException)
        {
            _statusLabel.Text = "Scan stopped.";
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"Error: {ex.Message}";
        }
        finally
        {
            _scanner.DirectoryDiscovered -= Scanner_DirectoryDiscovered;
            _scanner.DirectoryCompleted -= Scanner_DirectoryCompleted;
            _scanner.AncestorUpdated -= Scanner_AncestorUpdated;

            // Persist scan results in the background, then load executions and show changes.
            if (_rootNode is not null)
            {
                var capturedRoot = _rootNode;
                var capturedStartedAt = _scanStartedAt;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var persistence = new ScanPersistenceService();
                        await persistence.SaveScanResultsAsync(capturedRoot, capturedStartedAt);
                        var executions = await persistence.GetAllExecutionsAsync();
                        InvokeOnUiThread(() =>
                        {
                            LoadExecutions(executions);
                            RefreshSizeChangesGrid();
                        });
                    }
                    catch
                    {
                        // Persistence failures are non-fatal; do not crash the app.
                    }
                });
            }

            PopulateTopDirectories();
            IsBusy = false;
            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = null;
        }
    }

    private void CancelButton_Click(object? sender, EventArgs e)
    {
        _cancellationTokenSource?.Cancel();
    }

    private void Scanner_DirectoryDiscovered(object? sender, FileSystemNode node)
    {
        _treeUpdateQueue.Enqueue(node);
    }

    private void Scanner_DirectoryCompleted(object? sender, FileSystemNode node)
    {
        _treeUpdateQueue.Enqueue(node);

        var completed = Interlocked.Increment(ref _directoriesScannedCount);
        if (completed % 100 != 0)
        {
            return;
        }

        InvokeOnUiThread(PopulateTopDirectories);
    }

    private void Scanner_AncestorUpdated(object? sender, FileSystemNode node)
    {
        _treeUpdateQueue.Enqueue(node);
    }

    private bool IsBusy
    {
        get => _isBusy;
        set
        {
            _isBusy = value;
            _scanButton.Enabled = !_isBusy && _driveComboBox.SelectedItem != null;
            _cancelButton.Enabled = _isBusy;
            _progressBar.Visible = _isBusy;
        }
    }

    private void DriveComboBox_SelectedIndexChanged(object? sender, EventArgs e)
    {
        _scanButton.Enabled = !_isBusy && _driveComboBox.SelectedItem != null;
        UpdateStatusCount();
    }

    private void UpdateStatusCount()
    {
        var count = _driveComboBox.Items.Count;
        _statusLabel.Text = count == 0
            ? "No drives available."
            : $"{count} drive(s) available. Select a drive and click Scan.";
    }

    private void TreeListView_CellRightClick(object? sender, CellRightClickEventArgs e)
    {
        // Right-clicking does not select the row natively; do it for the context menu.
        if (e.Item is not null)
        {
            _treeListView.SelectObject(e.Item.RowObject);
        }
    }

    private void TreeListView_FormatRow(object? sender, FormatRowEventArgs e)
    {
        // Set both branches: OLV can reuse row objects, so never leave a stale color.
        e.Item.ForeColor = e.Model is FileSystemNode { HasError: true }
            ? Color.Red
            : SystemColors.WindowText;
    }

    private void OpenInExplorer_Click(object? sender, EventArgs e)
    {
        if (_treeListView.SelectedObject is FileSystemNode node)
        {
            OpenInExplorer(node);
        }
    }

    private void TopDirectoriesGrid_CellDoubleClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || _topDirectoriesGrid.Rows[e.RowIndex].DataBoundItem is not FileSystemNode node)
        {
            return;
        }

        OpenInExplorer(node);
    }

    private void SizeChangesGrid_CellDoubleClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || _sizeChangesGrid.Rows[e.RowIndex].DataBoundItem is not Data.Persistence.DirectoryChangeDto dto)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dto.Path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to open Explorer: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void OpenInExplorer(FileSystemNode node)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{node.Path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to open Explorer: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void InvokeOnUiThread(Action action)
    {
        if (InvokeRequired)
        {
            BeginInvoke(action);
        }
        else
        {
            action();
        }
    }

    private void PopulateTopDirectories()
    {
        // Rank scanned directories by the size of their own files only, excluding subdirectories.
        var top = _scanner.GetTopDirectories(TopDirectoriesCount);

        var hash = ComputeDirectoryHash(top);
        if (hash == _topDirectoriesHash)
        {
            return;
        }

        _topDirectoriesHash = hash;
        _topDirectoriesGrid.DataSource = top;
    }

    private void LoadExecutions(List<Data.Persistence.ExecutionDto> executions)
    {
        _executions = executions;

        // Detach the event handler while setting up to avoid premature refreshes.
        _currentExecCombo.SelectedIndexChanged -= ExecCombo_SelectedIndexChanged;
        _previousExecCombo.SelectedIndexChanged -= ExecCombo_SelectedIndexChanged;

        // Give each combo its own list copy so they don't interfere with each other.
        _currentExecCombo.DataSource = null;
        _currentExecCombo.DataSource = new List<Data.Persistence.ExecutionDto>(_executions);
        _currentExecCombo.DisplayMember = "DisplayText";
        _currentExecCombo.ValueMember = "Id";

        _previousExecCombo.DataSource = null;
        _previousExecCombo.DataSource = new List<Data.Persistence.ExecutionDto>(_executions);
        _previousExecCombo.DisplayMember = "DisplayText";
        _previousExecCombo.ValueMember = "Id";

        if (_executions.Count >= 1)
            _currentExecCombo.SelectedIndex = 0;
        if (_executions.Count >= 2)
            _previousExecCombo.SelectedIndex = 1;

        // Reattach after setup is complete.
        _currentExecCombo.SelectedIndexChanged += ExecCombo_SelectedIndexChanged;
        _previousExecCombo.SelectedIndexChanged += ExecCombo_SelectedIndexChanged;
    }

    private void ExecCombo_SelectedIndexChanged(object? sender, EventArgs e)
    {
        RefreshSizeChangesGrid();
    }

    private async void RefreshSizeChangesGrid()
    {
        if (_currentExecCombo.SelectedItem is not Data.Persistence.ExecutionDto current)
        {
            return;
        }

        if (_previousExecCombo.SelectedItem is Data.Persistence.ExecutionDto previous &&
            current.Id != previous.Id)
        {
            await LoadChangesAsync(current.Id, previous.Id,
                $"Changes: {current.DisplayText} vs {previous.DisplayText}");
        }
        else
        {
            await LoadTopDirectoriesAsync(current.Id, $"Top directories: {current.DisplayText}");
        }
    }

    private int SelectedTopChangesCount =>
        _topChangesCountCombo.SelectedItem is int count ? count : 50;

    private void ApplyChangesFilter()
    {
        var terms = _filterTextBox.Text.Split(
            new[] { ' ', ',' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (terms.Length == 0 || _loadedChanges is null)
        {
            _sizeChangesGrid.DataSource = _loadedChanges;
            return;
        }

        _sizeChangesGrid.DataSource = _loadedChanges
            .Where(c => terms.All(t =>
                c.Path.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                c.Name.Contains(t, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private async Task LoadChangesAsync(Guid currentId, Guid previousId, string title)
    {
        _scanNameLabel.Text = $"{title} — loading...";
        try
        {
            var persistence = new ScanPersistenceService();
            var changes = await persistence.GetChangedDirectoriesAsync(currentId, previousId, SelectedTopChangesCount);
            InvokeOnUiThread(() =>
            {
                _scanNameLabel.Text = title;
                _loadedChanges = changes;
                ApplyChangesFilter();
                if (changes.Count > 0)
                {
                    _tabControl.SelectedTab = _sizeChangesTabPage;
                }
            });
        }
        catch
        {
            // Non-fatal; grid stays empty.
            InvokeOnUiThread(() => _scanNameLabel.Text = title);
        }
    }

    private async Task LoadTopDirectoriesAsync(Guid executionId, string title)
    {
        _scanNameLabel.Text = $"{title} — loading...";
        try
        {
            var persistence = new ScanPersistenceService();
            var dirs = await persistence.GetTopDirectoriesAsync(executionId, SelectedTopChangesCount);
            InvokeOnUiThread(() =>
            {
                _scanNameLabel.Text = title;
                _loadedChanges = dirs;
                ApplyChangesFilter();
                if (dirs.Count > 0)
                {
                    _tabControl.SelectedTab = _sizeChangesTabPage;
                }
            });
        }
        catch
        {
            // Non-fatal; grid stays empty.
            InvokeOnUiThread(() => _scanNameLabel.Text = title);
        }
    }

    private static string ComputeDirectoryHash(IReadOnlyList<FileSystemNode> directories)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var node in directories)
        {
            builder.Append(node.Path).Append('|')
                   .Append(node.Name).Append('|')
                   .Append(node.DirectFileCount).Append('|')
                   .Append(node.DirectSizeInKb).Append(';');
        }

        using var md5 = System.Security.Cryptography.MD5.Create();
        var bytes = System.Text.Encoding.UTF8.GetBytes(builder.ToString());
        var hashBytes = md5.ComputeHash(bytes);
        return Convert.ToHexString(hashBytes);
    }
}
