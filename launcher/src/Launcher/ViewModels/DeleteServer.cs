using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;

using Launcher.Helpers;
using Launcher.Models;

using NLog;

namespace Launcher.ViewModels;

public partial class DeleteServer : Popup
{
    private readonly Logger _logger = LogManager.GetCurrentClassLogger();

    [ObservableProperty]
    private ServerInfo info;

    public override string Title => App.GetText("Text.Lodge.Remove.Title", Info.Name);

    /// <summary>What gets deleted, with its size: the server's whole folder under the launcher's data folder.</summary>
    public string Body { get; }

    /// <summary>The player's own game folder, when they chose one: deletion never reaches it (see <see cref="OnDeleteServerAsync"/>).</summary>
    public string? OwnFolderNote { get; }

    public bool HasOwnFolderNote => OwnFolderNote is not null;

    /// <summary>The confirm button names what it deletes (HANDOFF section 7).</summary>
    public string ConfirmLabel { get; }

    // Signed out of before the server goes, so the sign-in doesn't linger on the server.
    private readonly Server? _server;

    public DeleteServer(ServerInfo info, Server? server = null)
    {
        Info = info;
        _server = server;

        var megabytes = Math.Round(FolderSize(Path.Combine(Constants.SavePath, Info.SavePath)) / (1024d * 1024d))
            .ToString("N0", System.Globalization.CultureInfo.CurrentCulture);

        Body = App.GetText("Text.Lodge.Remove.Body", megabytes);
        ConfirmLabel = App.GetText("Text.Lodge.Remove.Button", megabytes);

        // Only say the player's folder is safe when it really is outside the folder being deleted.
        if (!string.IsNullOrEmpty(info.ClientDirectoryOverride) &&
            !IsInside(info.ClientDirectoryOverride, Path.Combine(Constants.SavePath, Info.SavePath)))
        {
            OwnFolderNote = App.GetText("Text.Lodge.Remove.OwnFolder", info.ClientDirectoryOverride);
        }
    }

    internal static bool IsInside(string path, string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;

        return full.StartsWith(parent, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private long FolderSize(string folder)
    {
        try
        {
            return Directory.Exists(folder)
                ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length)
                : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warn(ex, "Couldn't measure {Folder}.", folder);
            return 0;
        }
    }

    public override Task<bool> ProcessAsync()
    {
        ProgressDescription = App.GetText("Text.Delete_Server.Loading");
        return OnDeleteServerAsync();
    }

    private async Task<bool> OnDeleteServerAsync()
    {
        // Best effort and bounded (the HTTP client's timeout): the sign-in expires by itself if the server can't be reached.
        if (_server is not null)
            await _server.SignOutAsync();

        try
        {
            // Delete the server's directory and all its contents from the file system.
            var serverDirectoryPath = Path.Combine(Constants.SavePath, Info.SavePath);
            await ForceDeleteDirectoryAsync(serverDirectoryPath);
        }
        catch (Exception ex)
        {
            // If file deletion fails, notify the user and log the error.
            _logger.Error(ex, "Error deleting server directory for: {Name}", Info.Name);

            App.AddNotification("An error occurred while deleting server.", true);

            return false;
        }

        Settings.Instance.ServerInfoList.Remove(Info);
        Settings.Instance.Save();

        return true;
    }

    private async Task ForceDeleteDirectoryAsync(string path)
    {
        if (!Directory.Exists(path))
            return;

        await Task.Run(() =>
        {
            try
            {
                var directoryInfo = new DirectoryInfo(path);

                foreach (var info in directoryInfo.GetFileSystemInfos("*", SearchOption.AllDirectories))
                {
                    info.Attributes = FileAttributes.Normal;
                }

                // Delete the directory and all its contents.
                directoryInfo.Delete(true);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to forcefully delete directory: {Path}", path);
                throw; // Re-throw the exception to be caught by the calling method.
            }
        });
    }
}