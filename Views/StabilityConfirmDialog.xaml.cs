using System.Windows;
using System.Windows.Threading;

namespace RyzenTuner.Views;

/// <summary>
/// 15-second hardware Dead-Man Switch confirmation dialog.
/// Returns DialogResult == true ONLY if the user explicitly confirms stability before the timer expires;
/// otherwise auto-closes with DialogResult == false so the caller immediately reverts to the pre-apply snapshot.
/// </summary>
public partial class StabilityConfirmDialog : Window
{
    private readonly DispatcherTimer _timer;
    private int _secondsRemaining;
    private bool _userConfirmed;

    public bool UserConfirmed => _userConfirmed;

    public StabilityConfirmDialog(string title, string diffSummary, int timeoutSeconds = 15)
    {
        InitializeComponent();

        _secondsRemaining = Math.Clamp(timeoutSeconds, 5, 60);
        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "Conferma Stabilità Hardware" : title;
        DiffSummaryText.Text = string.IsNullOrWhiteSpace(diffSummary) ? "Modifica parametri hardware" : diffSummary;
        CountdownBar.Maximum = _secondsRemaining;
        UpdateCountdownUi();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnTimerTick;
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _secondsRemaining--;
        if (_secondsRemaining <= 0)
        {
            _timer.Stop();
            _userConfirmed = false;
            DialogResult = false;
            Close();
            return;
        }
        UpdateCountdownUi();
    }

    private void UpdateCountdownUi()
    {
        CountdownBar.Value = _secondsRemaining;
        SecondsBadge.Text = $"{_secondsRemaining}s";
        CountdownLabel.Text = $"Ripristino automatico di sicurezza tra {_secondsRemaining} s...";
    }

    private void ConfirmKeep_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _userConfirmed = true;
        DialogResult = true;
        Close();
    }

    private void RevertNow_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _userConfirmed = false;
        DialogResult = false;
        Close();
    }
}
