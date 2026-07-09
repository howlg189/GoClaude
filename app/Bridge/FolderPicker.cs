namespace GoClaude.App.Bridge;

/// <summary>
/// Native folder-picker dialog wrapper. Uses Microsoft.Win32.OpenFolderDialog
/// (available in WPF on .NET 8+). Returns null if the user cancels.
/// </summary>
internal static class FolderPicker
{
    public static string? PickFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select project folder",
            Multiselect = false,
        };

        bool? result = dialog.ShowDialog();
        return result == true ? dialog.FolderName : null;
    }
}
