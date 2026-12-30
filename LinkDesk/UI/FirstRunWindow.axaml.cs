using Avalonia.Controls;
using Avalonia.Interactivity;

namespace LinkDesk.UI;

public partial class FirstRunWindow : Window
{
    private readonly TaskCompletionSource<bool?> _dialogTcs = new();

    public string ChosenMachineName { get; private set; } = Environment.MachineName;

    public FirstRunWindow()
    {
        InitializeComponent();
        MachineNameTextBox.Text = Environment.MachineName;
        Opened += (_, _) =>
        {
            MachineNameTextBox.Focus();
            MachineNameTextBox.SelectAll();
        };
        Closed += (_, _) => _dialogTcs.TrySetResult(false);
    }

    public Task<bool?> ShowDialogAsync()
    {
        Show();
        return _dialogTcs.Task;
    }

    private void OnContinueClick(object? sender, RoutedEventArgs e)
    {
        string name = (MachineNameTextBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        ChosenMachineName = name;
        _dialogTcs.TrySetResult(true);
        Close();
    }
}
