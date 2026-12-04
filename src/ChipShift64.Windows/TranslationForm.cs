using Translator.Delivery;

namespace ChipShift64.Windows;

internal sealed class TranslationForm : Form
{
    private readonly TextBox _source = new()
    {
        ReadOnly = true,
        Dock = DockStyle.Fill,
        AccessibleName = "Original CHIPS.EXE"
    };
    private readonly TextBox _destination = new()
    {
        ReadOnly = true,
        Dock = DockStyle.Fill,
        AccessibleName = "Output executable"
    };
    private readonly Button _browse = new()
    {
        Text = "Choose CHIPS.EXE…",
        AutoSize = true
    };
    private readonly Button _chooseOutput = new()
    {
        Text = "Change output…",
        AutoSize = true,
        Enabled = false
    };
    private readonly Button _translate = new()
    {
        Text = "Translate",
        AutoSize = true,
        Enabled = false
    };
    private readonly Button _cancel = new()
    {
        Text = "Cancel",
        AutoSize = true,
        Enabled = false
    };
    private readonly Button _openFolder = new()
    {
        Text = "Open output folder",
        AutoSize = true,
        Enabled = false
    };
    private readonly Label _status = new()
    {
        Text = "Choose your original CHIPS.EXE to begin.",
        AutoSize = true,
        MaximumSize = new(650, 0),
        AccessibleName = "Translation status"
    };
    private readonly ProgressBar _progress = new()
    {
        Dock = DockStyle.Fill,
        Style = ProgressBarStyle.Marquee,
        Visible = false
    };
    private readonly RadioButton _windowsTarget = new()
    {
        Text = "Windows executable",
        AutoSize = true,
        Checked = true
    };
    private readonly RadioButton _n64Target = new()
    {
        Text = "Nintendo 64 ROM",
        AutoSize = true
    };
    private readonly TranslationService _service = TranslationTargets.CreateService();
    private CancellationTokenSource? _cancellation;
    private bool _closeWhenDone;

    public TranslationForm()
    {
        Text = "ChipShift64";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Name = "TranslationForm";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new(720, 280);
        MinimumSize = new(640, 319);
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new(12),
            ColumnCount = 2,
            RowCount = 9
        };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new(SizeType.AutoSize));
        for (var row = 0; row < 8; row++)
        {
            layout.RowStyles.Add(new(SizeType.AutoSize));
        }

        layout.RowStyles.Add(new(SizeType.Percent, 100));
        var intro = new Label
        {
            Text = "Translate your original Chip’s Challenge into a native Windows executable or a Nintendo 64 ROM.",
            AutoSize = true,
            Margin = new(3, 0, 3, 10)
        };
        layout.Controls.Add(intro, 0, 0);
        layout.SetColumnSpan(intro, 2);
        var targets = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new(0, 0, 0, 6),
            AccessibleName = "Output type"
        };
        targets.Controls.AddRange([new Label { Text = "Create:", AutoSize = true, Margin = new(3, 5, 6, 0) }, _windowsTarget, _n64Target]);
        layout.Controls.Add(targets, 0, 1);
        layout.SetColumnSpan(targets, 2);
        layout.Controls.Add(new Label { Text = "Original application", AutoSize = true }, 0, 2);
        layout.Controls.Add(_source, 0, 3);
        layout.Controls.Add(_browse, 1, 3);
        layout.Controls.Add(new Label { Text = "Output (existing files are never replaced)", AutoSize = true }, 0, 4);
        layout.Controls.Add(_destination, 0, 5);
        layout.Controls.Add(_chooseOutput, 1, 5);
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new(0, 6, 0, 6)
        };
        buttons.Controls.AddRange([_translate, _cancel, _openFolder]);
        layout.Controls.Add(buttons, 0, 6);
        layout.SetColumnSpan(buttons, 2);
        layout.Controls.Add(_progress, 0, 7);
        layout.SetColumnSpan(_progress, 2);
        layout.Controls.Add(_status, 0, 8);
        layout.SetColumnSpan(_status, 2);
        layout.SizeChanged += (_, _) =>
        {
            var width = Math.Max(1, layout.ClientSize.Width - layout.Padding.Horizontal - _status.Margin.Horizontal);
            intro.MaximumSize = _status.MaximumSize = new(width, 0);
        };
        Controls.Add(layout);
        _n64Target.CheckedChanged += (_, _) => TargetChanged();
        _browse.Click += (_, _) => SelectSource();
        _chooseOutput.Click += (_, _) => SelectOutput();
        _translate.Click += async (_, _) => await Translate();
        _cancel.Click += (_, _) =>
        {
            _cancellation?.Cancel();
            _cancel.Enabled = false;
            _status.Text = "Cancelling; staged files will be removed…";
        };
        _openFolder.Click += (_, _) =>
        {
            var start = new System.Diagnostics.ProcessStartInfo("explorer.exe")
            {
                UseShellExecute = true
            };
            start.ArgumentList.Add(Path.GetDirectoryName(_destination.Text)!);
            System.Diagnostics.Process.Start(start);
        };
        Shown += (_, _) => SelectSource();
        FormClosing += (_, e) =>
        {
            if (_cancellation is null)
            {
                return;
            }

            e.Cancel = true;
            _closeWhenDone = true;
            _cancellation.Cancel();
            _status.Text = "Cancelling before closing…";
        };
    }

    private void SelectSource()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Choose your original CHIPS.EXE",
            Filter = "Chip's Challenge (CHIPS.EXE)|CHIPS.EXE|Executables (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        _source.Text = dialog.FileName;
        _destination.Text = Path.Combine(Path.GetDirectoryName(dialog.FileName)!, DefaultOutputName);
        _chooseOutput.Enabled = _translate.Enabled = true;
        _openFolder.Enabled = false;
        _status.Text = "Ready. Original data, saves and existing output files will be preserved.";
    }

    private TranslationTarget Target => _n64Target.Checked ? TranslationTarget.N64Rom : TranslationTarget.WindowsAmd64;

    private string DefaultOutputName => Target == TranslationTarget.WindowsAmd64
        ? "CHIPS64.EXE"
        : _service.Targets.Single(t => t.Target == Target).DefaultOutputName;

    /// <summary>Switching the output type renames the proposed output to the new type's default, in the same folder.</summary>
    private void TargetChanged()
    {
        if (_destination.Text.Length > 0)
        {
            _destination.Text = Path.Combine(Path.GetDirectoryName(_destination.Text)!, DefaultOutputName);
            _openFolder.Enabled = false;
        }
    }

    private void SelectOutput()
    {
        string extension = Path.GetExtension(DefaultOutputName).TrimStart('.');
        using var dialog = new SaveFileDialog
        {
            Title = "Choose a new output filename",
            Filter = Target == TranslationTarget.WindowsAmd64
                ? "Windows executable (*.exe)|*.exe"
                : $"Nintendo 64 ROM (*.{extension})|*.{extension}",
            FileName = _destination.Text,
            AddExtension = true,
            DefaultExt = extension,
            OverwritePrompt = false,
            CheckPathExists = true
        };
        // No overwrite prompt: the service explicitly refuses every existing destination.
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _destination.Text = dialog.FileName;
            _openFolder.Enabled = false;
        }
    }

    private async Task Translate()
    {
        _cancellation = new();
        _browse.Enabled = _chooseOutput.Enabled = _translate.Enabled = _openFolder.Enabled = _windowsTarget.Enabled = _n64Target.Enabled = false;
        _cancel.Enabled = true;
        _progress.Visible = true;
        try
        {
            var current = _cancellation;
            var reporter = new Progress<TranslationProgress>(p =>
            {
                if (_cancellation == current && !current.IsCancellationRequested)
                {
                    _status.Text = p.Message;
                }
            });
            var target = Target;
            var result = await _service.TranslateAsync(new(_source.Text, _destination.Text, target), reporter, _cancellation.Token);
            _status.Text = target == TranslationTarget.WindowsAmd64
                ? $"Created {result.Output}. Launch it directly."
                : $"Created {result.Output}. Load it in a Nintendo 64 emulator or flash cart.";
            _openFolder.Enabled = true;
        }
        catch (OperationCanceledException)
        {
            _status.Text = "Cancelled. Existing files were preserved.";
        }
        catch (Exception e)
        {
            _status.Text = "Translation failed: " + e.Message;
            if (!_closeWhenDone)
            {
                MessageBox.Show(this, e.Message, "Translation could not complete", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            _progress.Visible = false;
            _cancel.Enabled = false;
            _browse.Enabled = _chooseOutput.Enabled = _translate.Enabled = _windowsTarget.Enabled = _n64Target.Enabled = true;
            if (_closeWhenDone)
            {
                Close();
            }
        }
    }
}
