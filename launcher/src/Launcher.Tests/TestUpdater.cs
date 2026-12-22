using System.IO;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Velopack;
using Velopack.Locators;

namespace Launcher.Tests;

/// <summary>
/// The launcher asks its updater (Velopack) for its own version, which goes into the User-Agent of every client it makes.
/// That only works in an installed launcher, so the tests get Velopack's stand-in: version 0.0.0, and nothing to update.
/// </summary>
[TestClass]
public static class TestUpdater
{
    [AssemblyInitialize]
    public static void Initialize(TestContext context)
    {
        VelopackApp.Build()
            .SetArgs([])
            .SetAutoApplyOnStartup(false)
            .SetLocator(new TestVelopackLocator("LauncherTests", "0.0.0", Path.GetTempPath()))
            .Run();
    }
}
