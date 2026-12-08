using System;
using System.Windows;
using System.Windows.Controls;
using ControlTower.Infrastructure.Configuration;

namespace ControlTower.Desktop
{
    /// <summary>
    /// Adds or edits one custom <c>launch.environments</c> entry. The dialog
    /// only collects and validates values; the Settings window owns saving.
    /// </summary>
    public partial class LaunchEnvironmentDialog : Window
    {
        private readonly LaunchEnvironmentOverride _existing;

        public LaunchEnvironmentDialog(LaunchEnvironmentOverride existing = null)
        {
            InitializeComponent();

            _existing = existing;
            TypeCombo.SelectedIndex = 0;
            if (existing != null)
            {
                Title = "Edit launch environment";
                HeadingText.Text = "Edit launch environment";
                OkButton.Content = "Apply";
                NameTextBox.Text = existing.Name ?? string.Empty;
                TypeCombo.SelectedIndex =
                    string.Equals((existing.Type ?? string.Empty).Trim(), "editor", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                CommandTextBox.Text = existing.Command ?? string.Empty;
                ArgumentsTextBox.Text = existing.Args ?? string.Empty;
                RemoteCommandTextBox.Text = existing.RemoteCommand ?? string.Empty;
                CopilotCompatibleCheckBox.IsChecked =
                    LaunchEnvironmentRules.TryParseFlag(existing.CopilotCompatible, out var flag) && flag;
            }

            UpdateTerminalOptions();
            Loaded += (_, _) => NameTextBox.Focus();
        }

        /// <summary>The entry as edited; null until the dialog is accepted.</summary>
        public LaunchEnvironmentOverride Result { get; private set; }

        private bool IsEditor => TypeCombo.SelectedIndex == 1;

        private void TypeChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateTerminalOptions();
        }

        private void UpdateTerminalOptions()
        {
            if (TerminalOptionsPanel != null)
            {
                TerminalOptionsPanel.Visibility = IsEditor ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void BrowseCommandClick(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select the command to run",
                Filter = "Programs and scripts|*.exe;*.cmd;*.bat;*.ps1|All files|*.*",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) == true)
            {
                CommandTextBox.Text = dialog.FileName;
            }
        }

        private void OkClick(object sender, RoutedEventArgs e)
        {
            var name = (NameTextBox.Text ?? string.Empty).Trim();
            var command = (CommandTextBox.Text ?? string.Empty).Trim();
            var arguments = (ArgumentsTextBox.Text ?? string.Empty).Trim();
            var remoteCommand = IsEditor ? string.Empty : (RemoteCommandTextBox.Text ?? string.Empty).Trim();

            if (name.Length == 0 || !LaunchEnvironmentRules.IsSingleLine(name))
            {
                ShowError("Enter a name for this launch environment.", NameTextBox);
                return;
            }

            if (!LaunchEnvironmentRules.IsValidCommand(command))
            {
                ShowError("Enter the command to run. It cannot contain double quotes; put options in Arguments.", CommandTextBox);
                return;
            }

            if (!LaunchEnvironmentRules.IsSingleLine(arguments))
            {
                ShowError("Arguments must be a single line.", ArgumentsTextBox);
                return;
            }

            if (!LaunchEnvironmentRules.IsSingleLine(remoteCommand))
            {
                ShowError("Remote command must be a single line.", RemoteCommandTextBox);
                return;
            }

            // Start from the stored entry so values this dialog does not show
            // (an icon set by hand in settings.yml) survive an edit.
            var result = _existing == null ? new LaunchEnvironmentOverride() : _existing.Clone();
            result.Name = name;
            result.Type = IsEditor ? "editor" : "terminal";
            result.Command = command;
            result.Args = arguments;
            result.RemoteCommand = remoteCommand.Length == 0 ? null : remoteCommand;
            result.CopilotCompatible = !IsEditor && CopilotCompatibleCheckBox.IsChecked == true ? "true" : null;

            Result = result;
            DialogResult = true;
            Close();
        }

        private void ShowError(string message, Control focus)
        {
            ErrorText.Text = message;
            ErrorText.Visibility = Visibility.Visible;
            focus.Focus();
        }

        private void CancelClick(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
