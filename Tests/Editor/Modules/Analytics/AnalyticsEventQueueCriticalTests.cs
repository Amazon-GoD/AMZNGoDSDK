using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace AMZNGoDSDK.Runtime.Tests
{
    /// <summary>
    /// Critical events in AnalyticsEventQueue (SDK 1.1.0): cp_iap_purchase_start,
    /// cp_iap_purchase_result and cp_click with "mode":"iap" are never evicted by ordinary events,
    /// may take the queue past 50 up to their own ceiling of 200, give way at the ceiling in a
    /// fixed order, and a result with a receipt_id is neither evicted nor refused.
    /// Only the pure helpers are used; PlayerPrefs is never touched.
    /// </summary>
    public class AnalyticsEventQueueCriticalTests
    {
        private const int Ceiling = 200;

        private static string Regular(int id) =>
            "{\"event_name\":\"cp_click\",\"placement\":\"interstitial\",\"id\":" + id + "}";

        private static string StoreClick(int id) =>
            "{\"event_name\":\"cp_click\",\"placement\":\"interstitial\",\"mode\":\"store\",\"id\":" + id + "}";

        private static string Banner(int id) =>
            "{\"event_name\":\"cp_impression\",\"placement\":\"banner\",\"mode\":\"iap\",\"id\":" + id + "}";

        private static string IapClick(int id) =>
            "{\"event_name\":\"cp_click\",\"placement\":\"hub\",\"mode\":\"iap\",\"id\":" + id + "}";

        private static string Start(int id) =>
            "{\"event_name\":\"cp_iap_purchase_start\",\"placement\":\"hub\",\"id\":" + id + "}";

        private static string Result(int id) =>
            "{\"event_name\":\"cp_iap_purchase_result\",\"result\":\"pending\",\"id\":" + id + "}";

        private static string ResultWithReceipt(int id) =>
            "{\"event_name\":\"cp_iap_purchase_result\",\"result\":\"success_new\",\"receipt_id\":\"r" + id + "\",\"id\":" + id + "}";

        private static List<string> Fill(int count, System.Func<int, string> make)
        {
            var events = new List<string>(count);
            for (int i = 0; i < count; i++)
                events.Add(make(i));
            return events;
        }

        // ---------- classification ----------

        [Test]
        public void IsCritical_PurchaseEventsAndIapClick_AreCritical()
        {
            Assert.IsTrue(AnalyticsEventQueue.IsCritical(IapClick(1)));
            Assert.IsTrue(AnalyticsEventQueue.IsCritical(Start(1)));
            Assert.IsTrue(AnalyticsEventQueue.IsCritical(Result(1)));
            Assert.IsTrue(AnalyticsEventQueue.IsCritical(ResultWithReceipt(1)));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("not json at all")]
        [TestCase("{\"event_name\":\"cp_click\"}")]
        [TestCase("{\"event_name\":\"cp_click\",\"mode\":\"store\"}")]
        [TestCase("{\"event_name\":\"cp_impression\",\"mode\":\"iap\",\"placement\":\"interstitial\"}")]
        [TestCase("{\"event_name\":\"cp_impression\",\"mode\":\"iap\",\"placement\":\"banner\"}")]
        [TestCase("{\"event_name\":\"cp_hub_open\"}")]
        [TestCase("{\"event_name\":\"cp_minigame_exit\"}")]
        [TestCase("{\"event_name\":\"iap_link\",\"receipt_id\":\"r1\"}")]
        public void IsCritical_EverythingElse_IsNot(string json)
        {
            Assert.IsFalse(AnalyticsEventQueue.IsCritical(json));
        }

        // The real payloads, not hand-written envelopes: the queue has to recognise what the builders emit.
        [Test]
        public void IsCritical_RecognisesTheBuildersOutput()
        {
            var iap = new CrossPromoEventContext { Mode = "iap", ClickId = "click-1" };
            var store = new CrossPromoEventContext { Mode = "store" };
            var data = new IapPurchaseEventData { Result = "success_new", Delivery = "live", Sku = "mg", AbGroup = string.Empty };

            Assert.IsTrue(AnalyticsEventQueue.IsCritical(AnalyticsModule.BuildCrossPromoEventJson(
                "cp_click", "iap:mg", "donor", "hash", 1764000000000L, "evt", "hub", 0, iap, string.Empty)));
            Assert.IsFalse(AnalyticsEventQueue.IsCritical(AnalyticsModule.BuildCrossPromoEventJson(
                "cp_click", "paid.app", "donor", "hash", 1764000000000L, "evt", "interstitial", 0, store, string.Empty)));
            Assert.IsFalse(AnalyticsEventQueue.IsCritical(AnalyticsModule.BuildCrossPromoEventJson(
                "cp_impression", "iap:mg", "donor", "hash", 1764000000000L, "evt", "interstitial", 0, iap, string.Empty)));
            Assert.IsTrue(AnalyticsEventQueue.IsCritical(
                AnalyticsModule.BuildIapPurchaseStartJson(data, "app", "hash", 1764000000000L, "evt", false)));
            Assert.IsTrue(AnalyticsEventQueue.IsCritical(
                AnalyticsModule.BuildIapPurchaseResultJson(data, "app", "hash", 1764000000000L, "evt", false)));
        }

        // ---------- ordinary events never evict a critical one ----------

        [Test]
        public void AddWithCapacity_SixtyRegularEvents_DoNotEvictCriticalOnes()
        {
            var events = new List<string>();
            AnalyticsEventQueue.AddWithCapacity(events, IapClick(1), out _);
            AnalyticsEventQueue.AddWithCapacity(events, Start(1), out _);
            AnalyticsEventQueue.AddWithCapacity(events, Result(1), out _);

            for (int i = 0; i < 60; i++)
                Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, Regular(i), out _));

            Assert.AreEqual(50, events.Count);
            Assert.IsTrue(events.Contains(IapClick(1)));
            Assert.IsTrue(events.Contains(Start(1)));
            Assert.IsTrue(events.Contains(Result(1)));
            // The oldest regular events went instead; the newest are all there.
            Assert.IsFalse(events.Contains(Regular(0)));
            Assert.IsFalse(events.Contains(Regular(12)));
            Assert.IsTrue(events.Contains(Regular(13)));
            Assert.AreEqual(Regular(59), events[49]);
        }

        [Test]
        public void AddWithCapacity_CriticalInTheMiddle_OldestRegularIsEvictedAroundIt()
        {
            var events = new List<string> { Start(1) };
            events.AddRange(Fill(49, Regular));

            bool added = AnalyticsEventQueue.AddWithCapacity(events, Regular(100), out bool evicted);

            Assert.IsTrue(added);
            Assert.IsTrue(evicted);
            Assert.AreEqual(50, events.Count);
            Assert.AreEqual(Start(1), events[0]);
            Assert.IsFalse(events.Contains(Regular(0)));
            Assert.AreEqual(Regular(1), events[1]);
        }

        [Test]
        public void AddWithCapacity_FullQueue_CriticalEventEvictsOldestBannerThenOldestRegular()
        {
            var events = Fill(48, Regular);
            events.Add(Banner(1));
            events.Add(Banner(2));

            Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, Start(1), out bool evictedBanner));
            Assert.IsTrue(evictedBanner);
            Assert.IsFalse(events.Contains(Banner(1)));
            Assert.IsTrue(events.Contains(Regular(0)));

            Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, Start(2), out _));
            Assert.IsFalse(events.Contains(Banner(2)));
            Assert.IsTrue(events.Contains(Regular(0)));

            Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, Start(3), out bool evictedRegular));
            Assert.IsTrue(evictedRegular);
            Assert.IsFalse(events.Contains(Regular(0)));
            Assert.AreEqual(50, events.Count);
        }

        [Test]
        public void AddWithCapacity_StoreClick_IsAnOrdinaryEvent()
        {
            var events = Fill(50, StoreClick);

            AnalyticsEventQueue.AddWithCapacity(events, Regular(100), out bool evicted);

            Assert.IsTrue(evicted);
            Assert.AreEqual(50, events.Count);
            Assert.IsFalse(events.Contains(StoreClick(0)));
        }

        [Test]
        public void ApplyCapacity_SixtyRegularAfterCritical_KeepsTheCriticalOne()
        {
            var events = new List<string> { ResultWithReceipt(1) };
            events.AddRange(Fill(60, Regular));

            var result = AnalyticsEventQueue.ApplyCapacity(events);

            Assert.AreEqual(50, result.Count);
            Assert.AreEqual(ResultWithReceipt(1), result[0]);
            Assert.AreEqual(Regular(59), result[49]);
        }

        // ---------- a queue of critical events grows past 50 ----------

        [Test]
        public void AddWithCapacity_OnlyCriticalEvents_ExceedFifty()
        {
            var events = new List<string>();
            for (int i = 0; i < 120; i++)
            {
                Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, Start(i), out bool evicted));
                Assert.IsFalse(evicted);
            }

            Assert.AreEqual(120, events.Count);
            Assert.AreEqual(Start(0), events[0]);
        }

        [Test]
        public void AddWithCapacity_RegularEventAmongFiftyCritical_IsAdmittedAndGoesFirst()
        {
            var events = Fill(50, Start);

            Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, Regular(1), out bool evicted));
            Assert.IsFalse(evicted);
            Assert.AreEqual(51, events.Count);

            // The next event, critical or not, takes the place of that ordinary one.
            Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, Start(99), out evicted));
            Assert.IsTrue(evicted);
            Assert.AreEqual(51, events.Count);
            Assert.IsFalse(events.Contains(Regular(1)));
            Assert.IsTrue(events.Contains(Start(0)));
        }

        [Test]
        public void ApplyCapacity_QueueOfCriticalEventsAboveFifty_IsLeftAsItIs()
        {
            var events = Fill(150, Result);

            var result = AnalyticsEventQueue.ApplyCapacity(events);

            Assert.AreNotSame(events, result);
            CollectionAssert.AreEqual(events, result);
        }

        // ---------- the ceiling of 200 ----------

        [Test]
        public void AddWithCapacity_AtTheCeiling_EvictsIapClickThenStartThenResultWithoutReceipt()
        {
            // Oldest first: results, then starts, then clicks. The order of eviction is by class, not by age.
            var events = new List<string>();
            events.AddRange(Fill(2, Result));
            events.AddRange(Fill(2, Start));
            events.AddRange(Fill(2, IapClick));
            for (int i = 0; events.Count < Ceiling; i++)
                events.Add(ResultWithReceipt(i));

            LogAssert.Expect(LogType.Error, new Regex("dropping the oldest cp_click \\(iap\\)"));
            Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, ResultWithReceipt(1000), out bool evicted));
            Assert.IsTrue(evicted);
            Assert.IsFalse(events.Contains(IapClick(0)));
            Assert.IsTrue(events.Contains(IapClick(1)));

            LogAssert.Expect(LogType.Error, new Regex("dropping the oldest cp_click \\(iap\\)"));
            Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, ResultWithReceipt(1001), out _));
            Assert.IsFalse(events.Contains(IapClick(1)));

            LogAssert.Expect(LogType.Error, new Regex("dropping the oldest cp_iap_purchase_start"));
            Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, ResultWithReceipt(1002), out _));
            Assert.IsFalse(events.Contains(Start(0)));
            Assert.IsTrue(events.Contains(Start(1)));

            LogAssert.Expect(LogType.Error, new Regex("dropping the oldest cp_iap_purchase_start"));
            Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, ResultWithReceipt(1003), out _));

            LogAssert.Expect(LogType.Error, new Regex("dropping the oldest cp_iap_purchase_result without a receipt"));
            Assert.IsTrue(AnalyticsEventQueue.AddWithCapacity(events, ResultWithReceipt(1004), out _));
            Assert.IsFalse(events.Contains(Result(0)));
            Assert.IsTrue(events.Contains(Result(1)));

            Assert.AreEqual(Ceiling, events.Count);
            Assert.IsTrue(events.Contains(ResultWithReceipt(0)), "a result with a receipt is never evicted");
        }

        [Test]
        public void AddWithCapacity_ResultWithReceipt_IsAcceptedAboveTheCeiling()
        {
            var events = Fill(Ceiling, ResultWithReceipt);

            for (int i = 0; i < 5; i++)
            {
                bool added = AnalyticsEventQueue.AddWithCapacity(events, ResultWithReceipt(1000 + i), out bool evicted);
                Assert.IsTrue(added);
                Assert.IsFalse(evicted);
            }

            Assert.AreEqual(Ceiling + 5, events.Count);
            Assert.AreEqual(ResultWithReceipt(0), events[0]);
            Assert.AreEqual(ResultWithReceipt(1004), events[Ceiling + 4]);
        }

        [Test]
        public void AddWithCapacity_CeilingOfReceipts_RefusesOtherCriticalEventsWithAnError()
        {
            var events = Fill(Ceiling, ResultWithReceipt);

            LogAssert.Expect(LogType.Error, new Regex("cp_iap_purchase_start not queued"));
            Assert.IsFalse(AnalyticsEventQueue.AddWithCapacity(events, Start(1), out bool evicted));
            Assert.IsFalse(evicted);

            LogAssert.Expect(LogType.Error, new Regex("cp_click \\(iap\\) not queued"));
            Assert.IsFalse(AnalyticsEventQueue.AddWithCapacity(events, IapClick(1), out _));

            LogAssert.Expect(LogType.Error, new Regex("cp_iap_purchase_result without a receipt not queued"));
            Assert.IsFalse(AnalyticsEventQueue.AddWithCapacity(events, Result(1), out _));

            Assert.AreEqual(Ceiling, events.Count);
        }

        [Test]
        public void AddWithCapacity_CeilingOfCriticalEvents_RefusesRegularAndBannerEvents()
        {
            var events = Fill(Ceiling, Start);

            Assert.IsFalse(AnalyticsEventQueue.AddWithCapacity(events, Regular(1), out bool evicted));
            Assert.IsFalse(evicted);
            Assert.IsFalse(AnalyticsEventQueue.AddWithCapacity(events, Banner(1), out _));

            Assert.AreEqual(Ceiling, events.Count);
            Assert.AreEqual(Start(0), events[0]);
        }

        [Test]
        public void ApplyCapacity_ReceiptsAboveTheCeiling_AreAllKept()
        {
            var events = Fill(Ceiling + 7, ResultWithReceipt);

            var result = AnalyticsEventQueue.ApplyCapacity(events);

            CollectionAssert.AreEqual(events, result);
        }
    }
}
