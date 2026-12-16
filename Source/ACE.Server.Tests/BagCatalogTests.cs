using System;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ACE.Server.Command.Handlers;
using ACE.Server.Managers;

namespace ACE.Server.Tests
{
    /// <summary>The Salvage Bag catalogue's wire for plugins (BagCatalog, /bagcatalog): the chunking, the version and the ask limit.</summary>
    [TestClass]
    public class BagCatalogTests
    {
        [TestMethod]
        public void Lines_JoinBackToTheJson()
        {
            var json = "{\"a\":\"" + new string('x', BagCatalog.Chunk * 2 + 17) + "\"}";
            var lines = BagCatalog.Lines(json, "v1");
            Assert.AreEqual(3, lines.Count);
            var joined = string.Concat(lines.Select((l, i) =>
            {
                var head = $"[[BC+]]v1|{i + 1}/3|";
                Assert.IsTrue(l.StartsWith(head, StringComparison.Ordinal), l.Substring(0, 30));
                Assert.IsTrue(l.Length - head.Length <= BagCatalog.Chunk);
                return l.Substring(head.Length);
            }));
            Assert.AreEqual(json, joined);
        }

        [TestMethod]
        public void Lines_ExactChunkAndEmpty()
        {
            Assert.AreEqual(1, BagCatalog.Lines(new string('y', BagCatalog.Chunk), "v").Count);
            Assert.AreEqual(2, BagCatalog.Lines(new string('y', BagCatalog.Chunk + 1), "v").Count);
            var empty = BagCatalog.Lines("", "v");
            Assert.AreEqual(1, empty.Count);
            Assert.AreEqual("[[BC+]]v|1/1|", empty[0]);
        }

        [TestMethod]
        public void Version_IsStableAndFollowsTheContent()
        {
            var a = BagCatalog.VersionOf("{\"x\":1}");
            Assert.AreEqual(16, a.Length);
            Assert.IsTrue(a.All(c => "0123456789abcdef".Contains(c)));
            Assert.AreEqual(a, BagCatalog.VersionOf("{\"x\":1}"));
            Assert.AreNotEqual(a, BagCatalog.VersionOf("{\"x\":2}"));
        }

        [TestMethod]
        public void Serialize_KeepsPlusSigns()
        {
            Assert.AreEqual("{\"grade\":\"A+\"}", BagCatalog.Serialize(new { grade = "A+" }));
        }

        [TestMethod]
        public void MayAsk_LimitsEachKindOnItsOwn()
        {
            const uint who = 0x50FFFF01;
            const double login = 1_765_000_000.25;
            const long t0 = 5_000_000;
            long S(double seconds) => t0 + (long)(seconds * 1000);
            var version = (long)BagCatalogCommands.VersionEvery.TotalMilliseconds;
            var catalog = (long)BagCatalogCommands.CatalogEvery.TotalMilliseconds;
            Assert.IsTrue(BagCatalogCommands.MayAsk(who, login, "version", t0));
            Assert.IsFalse(BagCatalogCommands.MayAsk(who, login, "version", S(1)));
            Assert.IsTrue(BagCatalogCommands.MayAsk(who, login, "catalog", S(1)));
            Assert.IsTrue(BagCatalogCommands.MayAsk(who, login, "version", t0 + version));
            Assert.IsFalse(BagCatalogCommands.MayAsk(who, login, "catalog", S(10)));
            Assert.IsTrue(BagCatalogCommands.MayAsk(who, login, "catalog", S(1) + catalog));
            Assert.IsTrue(BagCatalogCommands.MayAsk(who + 1, login, "catalog", S(2)));   // another character
        }

        [TestMethod]
        public void MayAsk_ARelogAsksAgainAtOnce()
        {
            const uint who = 0x50FFFF11;
            const long t0 = 9_000_000;
            Assert.IsTrue(BagCatalogCommands.MayAsk(who, 1_765_000_000.5, "catalog", t0));
            Assert.IsTrue(BagCatalogCommands.MayAsk(who, 1_765_000_030.5, "catalog", t0 + 3000));   // a new login
        }

        [TestMethod]
        public void AsciiOnly_EscapesAboveSevenBits()
        {
            Assert.AreEqual("{\"n\":\"Caf\\u00e9 A+\"}", BagCatalog.AsciiOnly("{\"n\":\"Caf\u00e9 A+\"}"));
            Assert.AreEqual("plain", BagCatalog.AsciiOnly("plain"));
        }
    }
}
