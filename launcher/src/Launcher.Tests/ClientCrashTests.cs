using System;
using System.IO;
using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Launcher.Helpers;

namespace Launcher.Tests;

[TestClass]
public class ClientCrashTests
{
    // The end of FreeRealms.log after a failed start (Nate's PC, 2026-12-15), with the command line left out.
    private const string FailedStart =
        "2026-12-14\t17:53:40\t\t1797299620\t1\t4\t4307096000\tStarting the game client.\n" +
        "2026-12-14\t17:53:41\t\t1797299620\t167\t2\t4307097301\tInitDevice() failed: D3D CreateDevice failed Fullscreen=false, Width=1986, Height=1129, Depth=32\n" +
        "2026-12-14\t17:53:42\t\t1797299620\t170\t2\t4307097346\tInitDevice() failed: D3D CreateDevice failed Fullscreen=true, Width=1024, Height=768, Depth=32\n" +
        "2026-12-14\t17:53:42\t\t1797299620\t171\t2\t4307097351\tFailed to construct the 3D display. Exiting.\n" +
        "2026-12-14\t17:53:42\t\t1797299620\t172\t1\t4307097351\tfailed ConstructDisplay3D\n";

    private const string GoodStart =
        "2026-12-14\t18:00:00\t\t1797299620\t1\t4\t4307096000\tStarting the game client.\n" +
        "2026-12-14\t18:00:01\t\t1797299620\t165\t4\t4307097209\t***DisplayAttributes full:false x:509 y:177 width:1024 height:768\n" +
        "2026-12-14\t18:00:05\t\t1797299620\t281\t2\t4307363682\tAssetDeliveryIndirect::GetAssetData failed, asset not in manifest: sg_dressing_room.odd\n";

    private string _folder = null!;

    [TestInitialize]
    public void Setup()
    {
        _folder = Path.Combine(Path.GetTempPath(), "ClientCrashTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_folder, "Logs"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private string WriteLog(string text)
    {
        var path = ClientCrash.LogPath(_folder);
        File.WriteAllText(path, text, Encoding.Latin1);
        return path;
    }

    [TestMethod]
    public void A_failed_start_is_recognised()
    {
        Assert.IsTrue(ClientCrash.ShowsDisplayFailure(FailedStart));
    }

    [TestMethod]
    public void A_good_start_is_not()
    {
        Assert.IsFalse(ClientCrash.ShowsDisplayFailure(GoodStart));
        Assert.IsFalse(ClientCrash.ShowsDisplayFailure(""));
    }

    [TestMethod]
    public void Only_the_last_start_counts()
    {
        // A log that kept an earlier failed start, then a good one.
        Assert.IsFalse(ClientCrash.ShowsDisplayFailure(FailedStart + GoodStart));
        Assert.IsTrue(ClientCrash.ShowsDisplayFailure(GoodStart + FailedStart));
    }

    [TestMethod]
    public void The_log_file_after_this_launch_is_read()
    {
        var path = WriteLog(FailedStart);

        Assert.IsTrue(ClientCrash.LogShowsDisplayFailure(path, DateTime.UtcNow.AddSeconds(-5)));
    }

    [TestMethod]
    public void A_log_from_before_this_launch_is_ignored()
    {
        var path = WriteLog(FailedStart);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-10));

        Assert.IsFalse(ClientCrash.LogShowsDisplayFailure(path, DateTime.UtcNow.AddSeconds(-5)));
    }

    [TestMethod]
    public void No_log_means_no_warning()
    {
        Assert.IsFalse(ClientCrash.LogShowsDisplayFailure(ClientCrash.LogPath(_folder), DateTime.UtcNow));
        Assert.IsFalse(ClientCrash.LogShowsDisplayFailure(Path.Combine(_folder, "missing", "Logs", "FreeRealms.log"), DateTime.UtcNow));
    }

    [TestMethod]
    public void Only_the_end_of_a_long_log_is_read()
    {
        // A failure long before the end (far outside the tail) isn't this start's.
        var path = WriteLog(FailedStart + new string('x', ClientCrash.TailBytes * 2) + "\n");

        Assert.IsFalse(ClientCrash.LogShowsDisplayFailure(path, DateTime.UtcNow.AddSeconds(-5)));

        path = WriteLog(new string('x', ClientCrash.TailBytes * 2) + "\n" + FailedStart);

        Assert.IsTrue(ClientCrash.LogShowsDisplayFailure(path, DateTime.UtcNow.AddSeconds(-5)));
    }

    [TestMethod]
    public void A_log_the_client_still_holds_open_is_read()
    {
        var path = WriteLog(FailedStart);

        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        Assert.IsTrue(ClientCrash.LogShowsDisplayFailure(path, DateTime.UtcNow.AddSeconds(-5)));
    }

    [TestMethod]
    public void The_warning_is_for_a_quick_exit_with_the_failure_logged()
    {
        Assert.IsTrue(ClientCrash.ShouldWarn(TimeSpan.FromSeconds(5), logShowsDisplayFailure: true));
        Assert.IsFalse(ClientCrash.ShouldWarn(TimeSpan.FromSeconds(5), logShowsDisplayFailure: false));
        Assert.IsFalse(ClientCrash.ShouldWarn(TimeSpan.FromMinutes(30), logShowsDisplayFailure: true));
        Assert.IsFalse(ClientCrash.ShouldWarn(TimeSpan.FromSeconds(-1), logShowsDisplayFailure: true));
    }
}
