using System.IO;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Launcher.ViewModels;

namespace Launcher.Tests;

/// <summary>
/// The Remove server confirm only says the player's own game folder "isn't touched" when that folder is really outside
/// the server folder being deleted.
/// </summary>
[TestClass]
public sealed class RemoveServerTests
{
    private static readonly string Data = Path.Combine(Path.GetTempPath(), "EvergroveLauncherData", "Servers", "Free Realms Evergrove");

    [TestMethod]
    public void FolderInsideTheServerFolder_IsInside()
    {
        Assert.IsTrue(DeleteServer.IsInside(Path.Combine(Data, "Client"), Data));
        Assert.IsTrue(DeleteServer.IsInside(Data, Data));
        Assert.IsTrue(DeleteServer.IsInside(Data + Path.DirectorySeparatorChar, Data));
    }

    [TestMethod]
    public void OtherFolders_AreOutside()
    {
        Assert.IsFalse(DeleteServer.IsInside(Path.Combine(Path.GetTempPath(), "Games", "Free Realms"), Data));

        // A sibling whose name starts the same isn't inside.
        Assert.IsFalse(DeleteServer.IsInside(Data + " (old)", Data));
        Assert.IsFalse(DeleteServer.IsInside(Path.GetDirectoryName(Data)!, Data));
    }
}
