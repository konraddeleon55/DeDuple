using System.IO;
using System.Windows;
using DeDuple.ViewModels;
using Microsoft.Win32;

namespace DeDuple;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        ViewModel = new MainViewModel(
            pickFoldersCallback: PickFolders,
            confirmCallback: ConfirmAction,
            notifyCallback: NotifyUser,
            pickDestinationFolderCallback: PickDestinationFolder);

        DataContext = ViewModel;
    }

    public MainViewModel ViewModel { get; }

    private IReadOnlyList<string> PickFolders()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select folder(s) to scan for duplicate images",
            Multiselect = true
        };

        return dialog.ShowDialog(this) == true
            ? dialog.FolderNames
            : [];
    }

    private string? PickDestinationFolder(string? initialDirectory)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose destination folder for 'Originals' and 'For deletion'",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        return dialog.ShowDialog(this) == true
            ? dialog.FolderName
            : null;
    }

    private bool ConfirmAction(string title, string message)
    {
        var result = MessageBox.Show(
            this,
            message,
            title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        return result == MessageBoxResult.Yes;
    }

    private void NotifyUser(string title, string message)
    {
        MessageBox.Show(
            this,
            message,
            title,
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (!ViewModel.IsBusy && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] items && items.Any(Directory.Exists))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
        }

        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (ViewModel.IsBusy || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] items)
        {
            var folders = items.Where(Directory.Exists).ToList();
            if (folders.Count > 0)
            {
                ViewModel.AddFolders(folders);
            }
        }
    }
}
