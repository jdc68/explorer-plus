using System.IO;
using System.Windows;
using ExplorerPlus.App.ViewModels;

namespace ExplorerPlus.App.Views;

public partial class MainWindow
{
    private static bool CanChecksum(IReadOnlyList<ItemViewModel> items) =>
        items is [{ IsFolder: false, Entry.Path: { } path }] && Path.IsPathFullyQualified(path);

    private static bool TryCopy(string text)
    {
        try { Clipboard.SetText(text); return true; }
        catch (Exception) { return false; }
    }

    private async void ShowChecksum(IReadOnlyList<ItemViewModel> items)
    {
        if (!CanChecksum(items)) { ViewModel.ShowNotice("Select one file to get its SHA-256."); return; }
        var path = items[0].Entry.Path!;
        try
        {
            if (await ChecksumWindow.ComputeAsync(this, path) is not { } hash) return;
            var message = $"{Path.GetFileName(path)}. " + (TryCopy(hash) ? "Copied to the clipboard." : "Couldn't copy it to the clipboard.");
            if (PromptWindow.Ask(this, "SHA-256", message, hash, "Copy") is not null && !TryCopy(hash))
                ViewModel.ShowNotice("Couldn't copy it to the clipboard.");
        }
        catch (Exception ex) { ViewModel.ShowNotice(ex.Message); }
    }
}
