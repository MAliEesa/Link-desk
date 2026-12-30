using System.Windows;

namespace LinkDesk.UI;

public partial class FirstRunWindow : Window
{
    public string ChosenMachineName { get; private set; } = Environment.MachineName;

    public FirstRunWindow()
    {
        InitializeComponent();
        MachineNameTextBox.Text = Environment.MachineName;
        MachineNameTextBox.SelectAll();
        MachineNameTextBox.Focus();
    }

    private void OnContinueClick(object sender, RoutedEventArgs e)
    {
        string name = MachineNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            System.Windows.MessageBox.Show(
                "Please enter a name for this PC.",
                "LinkDesk",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        ChosenMachineName = name;
        DialogResult = true;
        Close();
    }
}
