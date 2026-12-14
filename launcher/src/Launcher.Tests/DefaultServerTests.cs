using Microsoft.VisualStudio.TestTools.UnitTesting;

using Launcher.ViewModels;

namespace Launcher.Tests;

/// <summary>
/// Evergrove (the launcher's default server) gets the designed welcome copy; any other server shows its own
/// description. The match must not be fooled by a look-alike address.
/// </summary>
[TestClass]
public sealed class DefaultServerTests
{
    private const string Default = "https://play.evergrove.fyi";

    [TestMethod]
    [DataRow("https://play.evergrove.fyi")]
    [DataRow("https://play.evergrove.fyi/")]
    [DataRow("https://PLAY.Evergrove.fyi")]
    [DataRow("https://play.evergrove.fyi:443/")]
    public void SameServerMatches(string url) => Assert.IsTrue(Server.IsSameServer(url, Default));

    [TestMethod]
    [DataRow("http://play.evergrove.fyi")]
    [DataRow("https://play.evergrove.fyi.example.com")]
    [DataRow("https://evergrove.fyi")]
    [DataRow("https://play.evergrove.fyi:8443")]
    [DataRow("https://play.evergrove.fyi/other")]
    [DataRow("not a url")]
    [DataRow("")]
    [DataRow(null)]
    public void OtherServersDoNotMatch(string? url) => Assert.IsFalse(Server.IsSameServer(url, Default));
}
