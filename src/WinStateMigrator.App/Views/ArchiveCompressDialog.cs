using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WinStateMigrator.Core.Models;

namespace WinStateMigrator.App.Views;

/// <summary>
/// Full self-sufficient 7-Zip / WinRAR-class dark compression &amp; encryption dialog:
/// - Formats: .7z, .zip, .tar.zst, .tar.gz, .tar.xz, .tar.bz2, .tar
/// - Compression Method (LZMA2 / LZMA / PPMd / BZip2 / Deflate / Deflate64 / Store) &amp; Dictionary Size
/// - Encryption: AES-256 / AES-192 / AES-128 / ZipCrypto + .7z header encryption + strength meter + password generator
/// - Split Volumes, CPU Threads, Solid Archive, Auto-Verify CRC after creation, Optional Recycle-Bin source cleanup
/// </summary>
public sealed class ArchiveCompressDialog : Window
{
    private readonly TextBox _nameBox;
    private readonly TextBox _folderBox;
    private readonly ComboBox _formatCombo;
    private readonly ComboBox _levelCombo;
    private readonly ComboBox _methodCombo;
    private readonly ComboBox _dictCombo;
    private readonly ComboBox _splitCombo;
    private readonly TextBox _customSplitMbBox;
    private readonly ComboBox _threadsCombo;
    private readonly ComboBox _zipEncCombo;
    private readonly PasswordBox _passwordBox;
    private readonly TextBox _passwordPlainBox;
    private readonly PasswordBox _confirmPasswordBox;
    private readonly TextBox _confirmPlainBox;
    private readonly CheckBox _showPasswordCheck;
    private readonly TextBlock _strengthText;
    private readonly CheckBox _encryptHeadersCheck;
    private readonly CheckBox _solidCheck;
    private readonly CheckBox _verifyAfterCheck;
    private readonly CheckBox _deleteSourcesCheck;
    private readonly TextBlock _validationText;
    private bool _showPasswords;

    public ArchiveCreateOptions? ResultOptions { get; private set; }

    private ArchiveCompressDialog(
        IReadOnlyList<string> inputPaths,
        string defaultFolder,
        string defaultStem,
        ArchiveOutputFormat initialFormat)
    {
        Title = "Compress & Encrypt Archive (7-Zip / ZIP / TAR.ZST)";
        Width = 620;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = BrushFromHex("#111622");
        Foreground = BrushFromHex("#F3F4F6");

        var root = new StackPanel { Margin = new Thickness(20) };

        root.Children.Add(new TextBlock
        {
            Text = $"Compress {inputPaths.Count} selected item(s)",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushFromHex("#F9FAFB"),
            Margin = new Thickness(0, 0, 0, 3)
        });

        var previewNames = string.Join(", ", inputPaths.Take(3).Select(Path.GetFileName));
        if (inputPaths.Count > 3) previewNames += $", +{inputPaths.Count - 3} more";
        root.Children.Add(new TextBlock
        {
            Text = previewNames,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            Foreground = BrushFromHex("#9CA3AF"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 12)
        });

        // Archive Name + Output Folder
        root.Children.Add(MakeLabel("Archive File Name"));
        _nameBox = MakeTextBox(defaultStem + GetExtensionForFormat(initialFormat));
        _nameBox.Margin = new Thickness(0, 0, 0, 8);
        root.Children.Add(_nameBox);

        root.Children.Add(MakeLabel("Output Folder"));
        var folderGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        folderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _folderBox = MakeTextBox(defaultFolder);
        Grid.SetColumn(_folderBox, 0);
        folderGrid.Children.Add(_folderBox);
        var browseBtn = CreateButton("Browse...", "#252A36", "#3B4458", "#E5E7EB", () =>
        {
            var picked = WaomFolderPickerDialog.PickFolder(this, "Select Output Folder for Archive", _folderBox.Text);
            if (!string.IsNullOrWhiteSpace(picked)) _folderBox.Text = picked;
        });
        browseBtn.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(browseBtn, 1);
        folderGrid.Children.Add(browseBtn);
        root.Children.Add(folderGrid);

        // Row 1: Format + Compression Level
        var row1 = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.85, GridUnitType.Star) });

        var fmtPanel = new StackPanel();
        fmtPanel.Children.Add(MakeLabel("Archive Format"));
        _formatCombo = MakeComboBox(
        [
            "7-Zip (.7z) — Best Ratio + Header Encryption",
            "ZIP (.zip) — Universal Compatibility",
            "TAR.ZST (.tar.zst) — Ultra-Fast Zstd",
            "TAR.GZ (.tar.gz) — Standard GZip",
            "TAR.XZ (.tar.xz) — High-Ratio LZMA2",
            "TAR.BZ2 (.tar.bz2) — BZip2",
            "TAR (.tar) — Uncompressed Container"
        ], initialFormat switch
        {
            ArchiveOutputFormat.Zip => 1,
            ArchiveOutputFormat.TarZst => 2,
            ArchiveOutputFormat.TarGz => 3,
            ArchiveOutputFormat.TarXz => 4,
            ArchiveOutputFormat.TarBz2 => 5,
            ArchiveOutputFormat.Tar => 6,
            _ => 0
        });
        _formatCombo.SelectionChanged += (_, _) => OnFormatChanged();
        fmtPanel.Children.Add(_formatCombo);
        Grid.SetColumn(fmtPanel, 0);
        row1.Children.Add(fmtPanel);

        var lvlPanel = new StackPanel();
        lvlPanel.Children.Add(MakeLabel("Compression Level"));
        _levelCombo = MakeComboBox(
        [
            "Store (No Compression)",
            "Fast",
            "Normal (Recommended)",
            "High",
            "Ultra (Smallest Size)"
        ], 2);
        lvlPanel.Children.Add(_levelCombo);
        Grid.SetColumn(lvlPanel, 2);
        row1.Children.Add(lvlPanel);
        root.Children.Add(row1);

        // Row 2: Compression Method + Dictionary Size + CPU Threads
        var row2 = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.8, GridUnitType.Star) });

        var methodPanel = new StackPanel();
        methodPanel.Children.Add(MakeLabel("Compression Algorithm"));
        _methodCombo = MakeComboBox(
        [
            "Auto (Recommended)",
            "LZMA2 (.7z Multi-Core)",
            "LZMA (.7z Classic)",
            "PPMd (.7z Text/Docs)",
            "BZip2 (.7z)",
            "Deflate (.zip Standard)",
            "Deflate64 (.zip Tighter)",
            "Copy (Store)"
        ], 0);
        methodPanel.Children.Add(_methodCombo);
        Grid.SetColumn(methodPanel, 0);
        row2.Children.Add(methodPanel);

        var dictPanel = new StackPanel();
        dictPanel.Children.Add(MakeLabel("Dictionary Size (.7z)"));
        _dictCombo = MakeComboBox(
        [
            "Auto",
            "16 MB",
            "32 MB",
            "64 MB",
            "128 MB",
            "256 MB"
        ], 0);
        dictPanel.Children.Add(_dictCombo);
        Grid.SetColumn(dictPanel, 2);
        row2.Children.Add(dictPanel);

        var threadPanel = new StackPanel();
        threadPanel.Children.Add(MakeLabel("CPU Threads"));
        var maxThreads = Math.Max(1, Environment.ProcessorCount);
        var threadChoices = new List<string> { $"Auto ({maxThreads})" };
        foreach (var t in new[] { 1, 2, 4, 8, 16 })
        {
            if (t <= maxThreads) threadChoices.Add(t.ToString(CultureInfo.InvariantCulture));
        }
        _threadsCombo = MakeComboBox(threadChoices, 0);
        threadPanel.Children.Add(_threadsCombo);
        Grid.SetColumn(threadPanel, 4);
        row2.Children.Add(threadPanel);
        root.Children.Add(row2);

        // Row 3: Split Volumes
        var splitGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.6, GridUnitType.Star) });

        var splitPanel = new StackPanel();
        splitPanel.Children.Add(MakeLabel("Split into Volumes (.7z / .zip)"));
        _splitCombo = MakeComboBox(
        [
            "None (Single File)",
            "10 MB (Email)",
            "100 MB",
            "700 MB (CD)",
            "2,000 MB (2 GB)",
            "4,000 MB (FAT32)",
            "4,700 MB (DVD)",
            "Custom (MB)..."
        ], 0);
        _splitCombo.SelectionChanged += (_, _) =>
        {
            if (_customSplitMbBox is not null) _customSplitMbBox.IsEnabled = _splitCombo.SelectedIndex == 7;
        };
        splitPanel.Children.Add(_splitCombo);
        Grid.SetColumn(splitPanel, 0);
        splitGrid.Children.Add(splitPanel);

        var customPanel = new StackPanel();
        customPanel.Children.Add(MakeLabel("Custom MB"));
        _customSplitMbBox = MakeTextBox("500");
        _customSplitMbBox.IsEnabled = false;
        customPanel.Children.Add(_customSplitMbBox);
        Grid.SetColumn(customPanel, 2);
        splitGrid.Children.Add(customPanel);
        root.Children.Add(splitGrid);

        // Encryption Card
        var encCard = new Border
        {
            Background = BrushFromHex("#181E2C"),
            BorderBrush = BrushFromHex("#2A3244"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10)
        };
        var encStack = new StackPanel();

        var encHeaderGrid = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var genBtn = CreateButton("🎲 Generate Strong Password", "#24324D", "#3B82F6", "#93C5FD", GenerateStrongPassword);
        genBtn.Padding = new Thickness(9, 3, 9, 3);
        genBtn.FontSize = 11;
        genBtn.Margin = new Thickness(0);
        DockPanel.SetDock(genBtn, Dock.Right);
        encHeaderGrid.Children.Add(genBtn);
        encHeaderGrid.Children.Add(new TextBlock
        {
            Text = "Encryption & Security (Self-Sufficient AES-256 / ZipCrypto)",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushFromHex("#93C5FD"),
            VerticalAlignment = VerticalAlignment.Center
        });
        encStack.Children.Add(encHeaderGrid);

        var pwGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        pwGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pwGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        pwGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pwGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        pwGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });

        var p1 = new StackPanel();
        p1.Children.Add(MakeLabel("Password (optional)"));
        _passwordBox = MakePasswordBox();
        _passwordPlainBox = MakeTextBox(string.Empty);
        _passwordPlainBox.Visibility = Visibility.Collapsed;
        _passwordBox.PasswordChanged += (_, _) => UpdateStrengthMeter();
        _passwordPlainBox.TextChanged += (_, _) => UpdateStrengthMeter();
        p1.Children.Add(_passwordBox);
        p1.Children.Add(_passwordPlainBox);
        Grid.SetColumn(p1, 0);
        pwGrid.Children.Add(p1);

        var p2 = new StackPanel();
        p2.Children.Add(MakeLabel("Confirm Password"));
        _confirmPasswordBox = MakePasswordBox();
        _confirmPlainBox = MakeTextBox(string.Empty);
        _confirmPlainBox.Visibility = Visibility.Collapsed;
        p2.Children.Add(_confirmPasswordBox);
        p2.Children.Add(_confirmPlainBox);
        Grid.SetColumn(p2, 2);
        pwGrid.Children.Add(p2);

        var encAlgoPanel = new StackPanel();
        encAlgoPanel.Children.Add(MakeLabel("Encryption Cipher"));
        _zipEncCombo = MakeComboBox(
        [
            "AES-256 (Strongest)",
            "AES-192",
            "AES-128",
            "ZipCrypto (Legacy)"
        ], 0);
        encAlgoPanel.Children.Add(_zipEncCombo);
        Grid.SetColumn(encAlgoPanel, 4);
        pwGrid.Children.Add(encAlgoPanel);
        encStack.Children.Add(pwGrid);

        var pwMetaPanel = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        _strengthText = new TextBlock
        {
            Text = "No password (unencrypted)",
            FontSize = 11,
            Foreground = BrushFromHex("#9CA3AF"),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(_strengthText, Dock.Right);
        pwMetaPanel.Children.Add(_strengthText);

        _showPasswordCheck = new CheckBox
        {
            Content = "Show password",
            Foreground = BrushFromHex("#D1D5DB"),
            FontSize = 11.5
        };
        _showPasswordCheck.Checked += (_, _) => ToggleShowPasswords(true);
        _showPasswordCheck.Unchecked += (_, _) => ToggleShowPasswords(false);
        pwMetaPanel.Children.Add(_showPasswordCheck);
        encStack.Children.Add(pwMetaPanel);

        var checksPanel = new WrapPanel();
        _encryptHeadersCheck = new CheckBox
        {
            Content = "Encrypt file names (.7z headers)",
            Foreground = BrushFromHex("#D1D5DB"),
            FontSize = 11.5,
            IsChecked = true,
            Margin = new Thickness(0, 2, 16, 2)
        };
        _solidCheck = new CheckBox
        {
            Content = "Solid archive (.7z higher compression)",
            Foreground = BrushFromHex("#D1D5DB"),
            FontSize = 11.5,
            IsChecked = true,
            Margin = new Thickness(0, 2, 0, 2)
        };
        checksPanel.Children.Add(_encryptHeadersCheck);
        checksPanel.Children.Add(_solidCheck);
        encStack.Children.Add(checksPanel);
        encCard.Child = encStack;
        root.Children.Add(encCard);

        // Post-archive options
        var postPanel = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        _verifyAfterCheck = new CheckBox
        {
            Content = "Verify archive integrity (CRC/SHA) after creating",
            Foreground = BrushFromHex("#6EE7B7"),
            FontSize = 11.5,
            IsChecked = true,
            Margin = new Thickness(0, 2, 18, 2)
        };
        _deleteSourcesCheck = new CheckBox
        {
            Content = "Move source files to Recycle Bin after success",
            Foreground = BrushFromHex("#FCD34D"),
            FontSize = 11.5,
            IsChecked = false,
            Margin = new Thickness(0, 2, 0, 2)
        };
        postPanel.Children.Add(_verifyAfterCheck);
        postPanel.Children.Add(_deleteSourcesCheck);
        root.Children.Add(postPanel);

        _validationText = new TextBlock
        {
            Foreground = BrushFromHex("#FCA5A5"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 8)
        };
        root.Children.Add(_validationText);

        var btns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var cancelBtn = CreateButton("Cancel", "#1C212D", "#333A4B", "#9CA3AF", () =>
        {
            ResultOptions = null;
            DialogResult = false;
        });
        cancelBtn.IsCancel = true;

        var okBtn = CreateButton("Create Archive", "#1E3A8A", "#3B82F6", "#FFFFFF", Commit);
        okBtn.IsDefault = true;

        btns.Children.Add(cancelBtn);
        btns.Children.Add(okBtn);
        root.Children.Add(btns);

        Content = root;
        OnFormatChanged();
    }

    private void ToggleShowPasswords(bool show)
    {
        _showPasswords = show;
        if (show)
        {
            _passwordPlainBox.Text = _passwordBox.Password;
            _confirmPlainBox.Text = _confirmPasswordBox.Password;
            _passwordBox.Visibility = Visibility.Collapsed;
            _confirmPasswordBox.Visibility = Visibility.Collapsed;
            _passwordPlainBox.Visibility = Visibility.Visible;
            _confirmPlainBox.Visibility = Visibility.Visible;
        }
        else
        {
            _passwordBox.Password = _passwordPlainBox.Text;
            _confirmPasswordBox.Password = _confirmPlainBox.Text;
            _passwordPlainBox.Visibility = Visibility.Collapsed;
            _confirmPlainBox.Visibility = Visibility.Collapsed;
            _passwordBox.Visibility = Visibility.Visible;
            _confirmPasswordBox.Visibility = Visibility.Visible;
        }
        UpdateStrengthMeter();
    }

    private void GenerateStrongPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%&*-_";
        var chars = new char[20];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }
        var generated = new string(chars);
        _passwordBox.Password = generated;
        _confirmPasswordBox.Password = generated;
        _passwordPlainBox.Text = generated;
        _confirmPlainBox.Text = generated;
        _showPasswordCheck.IsChecked = true;
        try { Clipboard.SetText(generated); } catch { }
        UpdateStrengthMeter();
        _strengthText.Text = "Strong 20-char password generated & copied to clipboard!";
        _strengthText.Foreground = BrushFromHex("#34D399");
    }

    private string GetCurrentPassword() => _showPasswords ? _passwordPlainBox.Text : _passwordBox.Password;
    private string GetCurrentConfirm() => _showPasswords ? _confirmPlainBox.Text : _confirmPasswordBox.Password;

    private void UpdateStrengthMeter()
    {
        var pw = GetCurrentPassword();
        if (string.IsNullOrEmpty(pw))
        {
            _strengthText.Text = "No password (unencrypted)";
            _strengthText.Foreground = BrushFromHex("#9CA3AF");
            return;
        }

        var score = 0;
        if (pw.Length >= 8) score++;
        if (pw.Length >= 14) score++;
        if (pw.Any(char.IsUpper) && pw.Any(char.IsLower)) score++;
        if (pw.Any(char.IsDigit)) score++;
        if (pw.Any(c => !char.IsLetterOrDigit(c))) score++;

        var (label, color) = score switch
        {
            <= 1 => ("Strength: Weak", "#F87171"),
            2 => ("Strength: Fair", "#FBBF24"),
            3 or 4 => ("Strength: Strong", "#60A5FA"),
            _ => ("Strength: Very Strong (AES-256)", "#34D399")
        };
        _strengthText.Text = label;
        _strengthText.Foreground = BrushFromHex(color);
    }

    private ArchiveOutputFormat GetSelectedFormat() => _formatCombo.SelectedIndex switch
    {
        1 => ArchiveOutputFormat.Zip,
        2 => ArchiveOutputFormat.TarZst,
        3 => ArchiveOutputFormat.TarGz,
        4 => ArchiveOutputFormat.TarXz,
        5 => ArchiveOutputFormat.TarBz2,
        6 => ArchiveOutputFormat.Tar,
        _ => ArchiveOutputFormat.SevenZip
    };

    private static string GetExtensionForFormat(ArchiveOutputFormat format) => format switch
    {
        ArchiveOutputFormat.Zip => ".zip",
        ArchiveOutputFormat.TarZst => ".tar.zst",
        ArchiveOutputFormat.TarGz => ".tar.gz",
        ArchiveOutputFormat.TarXz => ".tar.xz",
        ArchiveOutputFormat.TarBz2 => ".tar.bz2",
        ArchiveOutputFormat.Tar => ".tar",
        _ => ".7z"
    };

    private void OnFormatChanged()
    {
        var fmt = GetSelectedFormat();
        var is7z = fmt == ArchiveOutputFormat.SevenZip;
        var isZip = fmt == ArchiveOutputFormat.Zip;
        var isZipOr7z = is7z || isZip;

        _methodCombo.IsEnabled = isZipOr7z;
        _dictCombo.IsEnabled = is7z;
        _encryptHeadersCheck.IsEnabled = is7z;
        _solidCheck.IsEnabled = is7z;
        _zipEncCombo.IsEnabled = isZip;
        _passwordBox.IsEnabled = isZipOr7z;
        _passwordPlainBox.IsEnabled = isZipOr7z;
        _confirmPasswordBox.IsEnabled = isZipOr7z;
        _confirmPlainBox.IsEnabled = isZipOr7z;
        _splitCombo.IsEnabled = isZipOr7z;
        if (_customSplitMbBox is not null) _customSplitMbBox.IsEnabled = isZipOr7z && _splitCombo.SelectedIndex == 7;

        var current = (_nameBox.Text ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(current))
        {
            string[] knownExts = [".tar.zst", ".tar.gz", ".tar.xz", ".tar.bz2", ".tar", ".7z", ".zip"];
            var stem = current;
            foreach (var ext in knownExts)
            {
                if (stem.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    stem = stem[..^ext.Length];
                    break;
                }
            }
            _nameBox.Text = stem + GetExtensionForFormat(fmt);
        }
    }

    private void Commit()
    {
        _validationText.Visibility = Visibility.Collapsed;

        var name = (_nameBox.Text ?? string.Empty).Trim();
        var folder = (_folderBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name)) { ShowError("Please enter an archive filename."); return; }
        if (string.IsNullOrWhiteSpace(folder)) { ShowError("Please choose an output folder."); return; }

        var fmt = GetSelectedFormat();
        var expectedExt = GetExtensionForFormat(fmt);
        if (!name.EndsWith(expectedExt, StringComparison.OrdinalIgnoreCase)) name += expectedExt;

        string? password = null;
        if (fmt is ArchiveOutputFormat.SevenZip or ArchiveOutputFormat.Zip)
        {
            var pw = GetCurrentPassword();
            var confirm = GetCurrentConfirm();
            if (!string.IsNullOrEmpty(pw) || !string.IsNullOrEmpty(confirm))
            {
                if (!string.Equals(pw, confirm, StringComparison.Ordinal))
                {
                    ShowError("Passwords do not match.");
                    return;
                }
                password = pw;
            }
        }

        long splitBytes = 0;
        if (fmt is ArchiveOutputFormat.SevenZip or ArchiveOutputFormat.Zip)
        {
            splitBytes = _splitCombo.SelectedIndex switch
            {
                1 => 10L * 1024 * 1024,
                2 => 100L * 1024 * 1024,
                3 => 700L * 1024 * 1024,
                4 => 2000L * 1024 * 1024,
                5 => 4000L * 1024 * 1024,
                6 => 4700L * 1024 * 1024,
                7 => ParseCustomSplitBytes(),
                _ => 0L
            };
            if (_splitCombo.SelectedIndex == 7 && splitBytes <= 0)
            {
                ShowError("Enter a valid positive split volume size in MB (e.g. 500).");
                return;
            }
        }

        var level = _levelCombo.SelectedIndex switch
        {
            0 => ArchiveCompressionLevel.Store,
            1 => ArchiveCompressionLevel.Fast,
            3 => ArchiveCompressionLevel.High,
            4 => ArchiveCompressionLevel.Ultra,
            _ => ArchiveCompressionLevel.Normal
        };

        var method = _methodCombo.SelectedIndex switch
        {
            1 => ArchiveCompressionMethodOption.Lzma2,
            2 => ArchiveCompressionMethodOption.Lzma,
            3 => ArchiveCompressionMethodOption.Ppmd,
            4 => ArchiveCompressionMethodOption.BZip2,
            5 => ArchiveCompressionMethodOption.Deflate,
            6 => ArchiveCompressionMethodOption.Deflate64,
            7 => ArchiveCompressionMethodOption.Copy,
            _ => ArchiveCompressionMethodOption.Auto
        };

        var dictMb = _dictCombo.SelectedIndex switch
        {
            1 => 16,
            2 => 32,
            3 => 64,
            4 => 128,
            5 => 256,
            _ => 0
        };

        var zipEnc = _zipEncCombo.SelectedIndex switch
        {
            1 => ArchiveZipEncryptionOption.Aes192,
            2 => ArchiveZipEncryptionOption.Aes128,
            3 => ArchiveZipEncryptionOption.ZipCrypto,
            _ => ArchiveZipEncryptionOption.Aes256
        };

        var threads = 0;
        if (_threadsCombo.SelectedIndex > 0 &&
            int.TryParse(_threadsCombo.SelectedItem?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedThreads))
        {
            threads = parsedThreads;
        }

        ResultOptions = new ArchiveCreateOptions(
            OutputPath: Path.Combine(folder, name),
            Format: fmt,
            Level: level,
            SplitVolumeBytes: splitBytes,
            Password: password,
            EncryptHeaders: fmt == ArchiveOutputFormat.SevenZip && _encryptHeadersCheck.IsChecked == true,
            SolidMode: fmt == ArchiveOutputFormat.SevenZip && _solidCheck.IsChecked == true,
            ThreadCount: threads,
            Method: method,
            ZipEncryption: zipEnc,
            DictionarySizeMb: dictMb,
            VerifyAfterCreate: _verifyAfterCheck.IsChecked == true,
            DeleteSourcesAfterSuccess: _deleteSourcesCheck.IsChecked == true);

        DialogResult = true;
    }

    private long ParseCustomSplitBytes()
    {
        if (long.TryParse(_customSplitMbBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb) && mb >= 1)
        {
            return mb * 1024L * 1024L;
        }
        return 0;
    }

    private void ShowError(string message)
    {
        _validationText.Text = message;
        _validationText.Visibility = Visibility.Visible;
    }

    public static ArchiveCreateOptions? Prompt(
        Window? owner,
        IReadOnlyList<string> inputPaths,
        string defaultFolder,
        string defaultStem,
        ArchiveOutputFormat initialFormat = ArchiveOutputFormat.SevenZip)
    {
        var dlg = new ArchiveCompressDialog(inputPaths, defaultFolder, defaultStem, initialFormat);
        if (owner is not null && owner.IsLoaded) dlg.Owner = owner;
        return dlg.ShowDialog() == true ? dlg.ResultOptions : null;
    }

    private static TextBlock MakeLabel(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Foreground = BrushFromHex("#9CA3AF"),
        Margin = new Thickness(0, 0, 0, 3)
    };

    private static TextBox MakeTextBox(string initial) => new()
    {
        Text = initial,
        Background = BrushFromHex("#1A2130"),
        BorderBrush = BrushFromHex("#3B4458"),
        BorderThickness = new Thickness(1),
        Foreground = BrushFromHex("#F9FAFB"),
        CaretBrush = BrushFromHex("#F9FAFB"),
        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        FontSize = 12,
        Padding = new Thickness(8, 5, 8, 5)
    };

    private static PasswordBox MakePasswordBox() => new()
    {
        Background = BrushFromHex("#1A2130"),
        BorderBrush = BrushFromHex("#3B4458"),
        BorderThickness = new Thickness(1),
        Foreground = BrushFromHex("#F9FAFB"),
        CaretBrush = BrushFromHex("#F9FAFB"),
        FontSize = 12,
        Padding = new Thickness(8, 5, 8, 5)
    };

    private static ComboBox MakeComboBox(IEnumerable<string> items, int selectedIndex)
    {
        var cb = new ComboBox { FontSize = 11.5, Padding = new Thickness(8, 5, 8, 5) };
        foreach (var item in items) cb.Items.Add(item);
        if (cb.Items.Count > 0) cb.SelectedIndex = Math.Clamp(selectedIndex, 0, cb.Items.Count - 1);
        return cb;
    }

    private static Button CreateButton(string text, string bgHex, string borderHex, string fgHex, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Background = BrushFromHex(bgHex),
            BorderBrush = BrushFromHex(borderHex),
            BorderThickness = new Thickness(1),
            Foreground = BrushFromHex(fgHex),
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(6, 4, 0, 0),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
}
