using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using RyzenTuner.Services;

namespace RyzenTuner.Views;

/// <summary>
/// Side-by-side floating helper window displaying DRAM timings &amp; voltages with the EXACT
/// section names, parameter names, and top-to-bottom order of AMD Ryzen Master (RAM -> Advanced Mode),
/// with 1-click clipboard copy on every field for error-free pasting into Ryzen Master.
/// </summary>
public partial class RyzenMasterDramHelperWindow : Window
{
    private readonly IReadOnlyList<DramPresetLibrary.RyzenMasterDramEntry> _allEntries;
    private readonly string _fullSheetText;
    private readonly Func<bool> _launchRyzenMaster;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public RyzenMasterDramHelperWindow(
        string presetName,
        IReadOnlyList<DramPresetLibrary.RyzenMasterDramEntry> entries,
        string fullSheetText,
        Func<bool> launchRyzenMaster)
    {
        InitializeComponent();
        _allEntries = entries;
        _fullSheetText = fullSheetText;
        _launchRyzenMaster = launchRyzenMaster;

        TxtPresetSubtitle.Text = $"Profilo attivo: {presetName}";
        ApplyEntryFilter();

        // Place neatly on the right edge of the primary work area so AMD Ryzen Master fits right beside it
        Rect wa = SystemParameters.WorkArea;
        Left = Math.Max(wa.Left + 16, wa.Right - Width - 18);
        Top = wa.Top + 48;

        SourceInitialized += (_, _) =>
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                int useDark = 1;
                if (hwnd != IntPtr.Zero) _ = DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
            }
            catch { }
        };
    }

    private void ApplyEntryFilter()
    {
        if (EntriesGrid == null) return;
        bool hideAuto = ChkHideAuto?.IsChecked == true;
        EntriesGrid.ItemsSource = hideAuto
            ? _allEntries.Where(e => !e.IsAuto).ToList()
            : _allEntries;
    }

    private void ChkHideAuto_Changed(object sender, RoutedEventArgs e) => ApplyEntryFilter();

    private void ChkTopmost_Changed(object sender, RoutedEventArgs e)
    {
        Topmost = ChkTopmost.IsChecked == true;
    }

    private void CopySingleValue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is DramPresetLibrary.RyzenMasterDramEntry entry)
        {
            try
            {
                Clipboard.SetText(entry.CopyValue);
                TxtCopyFeedback.Text = $"✓ Copiato {entry.RyzenMasterName} = {entry.CopyValue}";
            }
            catch { }
        }
    }

    private void CopyFullSheet_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_fullSheetText);
            TxtCopyFeedback.Text = "✓ Scheda Ryzen Master completa copiata!";
        }
        catch { }
    }

    private void OpenRyzenMaster_Click(object sender, RoutedEventArgs e)
    {
        if (!_launchRyzenMaster())
        {
            MessageBox.Show(
                "AMD Ryzen Master non rilevato nel percorso standard (C:\\Program Files\\AMD\\RyzenMaster\\bin\\AMD Ryzen Master.exe). Avvialo dal Menu Start.",
                "RyzenTuner",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }
}
