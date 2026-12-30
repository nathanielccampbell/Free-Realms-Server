using System;
using System.Collections.Generic;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Sanctuary.Game.Tests;

[TestClass]
public sealed class MainLoopTests
{
    private readonly MainLoop _loop = new(NullLogger<MainLoop>.Instance);
    private readonly List<string> _ran = [];

    [TestMethod]
    public void PostedWork_RunsInOrder_OnlyWhenTheLoopAsks()
    {
        _loop.Post(() => _ran.Add("first"));
        _loop.Post(() => _ran.Add("second"));
        Assert.IsEmpty(_ran);

        Assert.IsTrue(_loop.RunPosted());
        CollectionAssert.AreEqual(new[] { "first", "second" }, _ran);
        Assert.IsFalse(_loop.RunPosted(), "Nothing is left.");
    }

    [TestMethod]
    public void WorkThatThrows_DoesNotStopTheRest()
    {
        _loop.Post(() => throw new InvalidOperationException("on purpose"));
        _loop.Post(() => _ran.Add("after"));

        _loop.RunPosted();
        CollectionAssert.AreEqual(new[] { "after" }, _ran);
    }

    [TestMethod]
    public void WorkThatPostsMore_LeavesItForTheNextTurn()
    {
        _loop.Post(() => _loop.Post(() => _ran.Add("later")));

        _loop.RunPosted();
        Assert.IsEmpty(_ran, "Packets get their turn first.");
        _loop.RunPosted();
        CollectionAssert.AreEqual(new[] { "later" }, _ran);
    }
}
