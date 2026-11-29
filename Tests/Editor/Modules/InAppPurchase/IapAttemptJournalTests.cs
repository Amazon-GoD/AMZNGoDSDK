using System.Collections.Generic;
using NUnit.Framework;

namespace AMZNGoDSDK.Runtime.Tests
{
    /// <summary>In-memory stand-in for PlayerPrefs: a "restart" is a new journal over the same storage.</summary>
    internal sealed class MemoryAttemptStorage : IIapAttemptStorage
    {
        public readonly Dictionary<string, string> Values = new Dictionary<string, string>();
        public int Writes;

        public string Read(string key) => Values.TryGetValue(key, out var value) ? value : "";

        public void Write(string key, string value)
        {
            Values[key] = value;
            Writes++;
        }
    }

    /// <summary>
    /// IapAttemptJournal: persistence across a "restart", limits, the response-to-record lookup order, the
    /// receipt matching windows (the whole table, both clocks, the lower bound with owned_before), lifetimes
    /// with trusted time and the queries the module exposes. No PlayerPrefs: storage is injected.
    /// </summary>
    public class IapAttemptJournalTests
    {
        private const long T = 1764000000000L;   // device clock at the tap
        private const long Minute = IapHubConfig.MinuteMs;
        private const long Hour = IapHubConfig.HourMs;
        private const long Day = IapHubConfig.DayMs;
        private const string Sku = "mg_dino_merge";

        private MemoryAttemptStorage _storage;
        private IapAttemptJournal _journal;

        [SetUp]
        public void SetUp()
        {
            _storage = new MemoryAttemptStorage();
            _journal = new IapAttemptJournal(_storage);
        }

        private static IapPurchaseContext Ctx(string clickId, string abGroup = "iap_hub:iap")
        {
            return new IapPurchaseContext
            {
                ClickId = clickId,
                MiniGameId = Sku,
                Placement = "interstitial",
                CreativeTitle = "IAP Merge Dino 1",
                AbGroup = abGroup,
            };
        }

        private IapAttemptRecord Add(string clickId, string state, long startedTs = T, long trustedTs = 0,
            bool ownedBefore = false, string sku = Sku, string requestId = null)
        {
            var record = _journal.AddClicked(sku, Ctx(clickId), ownedBefore, sku, "$1.99", 1.99f, startedTs, trustedTs);
            if (state == IapAttemptJournal.StateStarted)
                _journal.MarkStarted(record, requestId, startedTs);
            else if (state != IapAttemptJournal.StateClicked)
            {
                _journal.MarkStarted(record, requestId, startedTs);
                _journal.SetState(record, state, startedTs);
            }
            return record;
        }

        private IapAttemptRecord Match(long purchaseDate, IapAttemptRecord exclude = null, IapAttemptRecord inFlight = null,
            bool includeClicked = true)
        {
            return _journal.MatchReceipt(Sku, purchaseDate, exclude, inFlight, includeClicked, out _);
        }

        // --- persistence ---

        [Test]
        public void Journal_SurvivesRestart_WithContextStateAndRequestId()
        {
            var ctx = Ctx("click-1");
            ctx.DonorMiniGame = "mg_robot_merge";
            ctx.HubSource = "home_icon";
            ctx.HubOpenId = "hub-open-1";
            var record = _journal.AddClicked(Sku, ctx, true, Sku, "$1.99", 1.99f, T, T + 150);
            _journal.MarkStarted(record, "req-1", T + 10);

            var restarted = new IapAttemptJournal(_storage);
            var loaded = restarted.FindForResponse("req-1", null, null, false);

            Assert.IsNotNull(loaded);
            Assert.AreEqual("click-1", loaded.ClickId);
            Assert.AreEqual(Sku, loaded.Sku);
            Assert.AreEqual(Sku, loaded.MiniGameId);
            Assert.AreEqual("interstitial", loaded.Placement);
            Assert.AreEqual("IAP Merge Dino 1", loaded.CreativeTitle);
            Assert.AreEqual("mg_robot_merge", loaded.DonorMiniGame);
            Assert.AreEqual("home_icon", loaded.HubSource);
            Assert.AreEqual("hub-open-1", loaded.HubOpenId);
            Assert.AreEqual("iap_hub:iap", loaded.AbGroup);
            Assert.IsTrue(loaded.AbGroupSet);
            Assert.AreEqual("$1.99", loaded.PriceDisplay);
            Assert.AreEqual(1.99f, loaded.PriceUsdSdk, 0.0001f);
            Assert.IsTrue(loaded.OwnedBefore);
            Assert.AreEqual(T, loaded.StartedTs);
            Assert.AreEqual(T + 150, loaded.StartedTrustedTs);
            Assert.AreEqual(IapAttemptJournal.StateStarted, loaded.State);
            Assert.AreEqual(T + 10, loaded.StateTs);
        }

        [Test]
        public void Journal_SavesOnEveryWrite()
        {
            int before = _storage.Writes;
            var record = _journal.AddClicked(Sku, Ctx("click-1"), false, Sku, null, 0f, T, 0);
            Assert.AreEqual(before + 1, _storage.Writes);

            _journal.MarkStarted(record, "req-1", T);
            Assert.AreEqual(before + 2, _storage.Writes);

            _journal.SetState(record, IapAttemptJournal.StatePending, T);
            Assert.AreEqual(before + 3, _storage.Writes);

            _journal.Close(record);
            Assert.AreEqual(before + 4, _storage.Writes);

            _journal.MarkReceiptReported("receipt-1");
            Assert.AreEqual(before + 5, _storage.Writes);
        }

        [Test]
        public void Journal_AbGroupNotPassed_StaysDistinctFromEmptyGroup_AfterRestart()
        {
            _journal.AddClicked(Sku, Ctx("click-null", abGroup: null), false, Sku, null, 0f, T, 0);
            _journal.AddClicked(Sku, Ctx("click-empty", abGroup: ""), false, Sku, null, 0f, T, 0);

            var restarted = new IapAttemptJournal(_storage);

            Assert.IsFalse(restarted.FindByClickId("click-null").AbGroupSet);
            Assert.IsTrue(restarted.FindByClickId("click-empty").AbGroupSet);
        }

        [Test]
        public void Journal_ClosedRecord_IsRemoved_AndStaysRemovedAfterRestart()
        {
            var record = Add("click-1", IapAttemptJournal.StateStarted);
            _journal.Close(record);

            Assert.IsEmpty(_journal.Records);
            Assert.IsEmpty(new IapAttemptJournal(_storage).Records);
        }

        [Test]
        public void Journal_CorruptStorage_LoadsEmpty()
        {
            _storage.Values[IapPrefsKeys.HubAttempts] = "{not json";
            _storage.Values[IapPrefsKeys.HubReportedReceipts] = "[[[";

            var journal = new IapAttemptJournal(_storage);

            Assert.IsEmpty(journal.Records);
            Assert.IsFalse(journal.IsReceiptReported("anything"));
        }

        [Test]
        public void Journal_EmptyClickId_GetsGeneratedId()
        {
            var record = _journal.AddClicked(Sku, new IapPurchaseContext(), false, Sku, null, 0f, T, 0);

            Assert.AreEqual(36, record.ClickId.Length);
            Assert.AreEqual(Sku, record.MiniGameId);
        }

        // --- limits ---

        [Test]
        public void Limits_FourthOpenRecordOfSku_EvictsOldest()
        {
            Add("click-1", IapAttemptJournal.StatePending, T);
            Add("click-2", IapAttemptJournal.StateStarted, T + 1);
            Add("click-3", IapAttemptJournal.StateStarted, T + 2);
            Add("click-4", IapAttemptJournal.StateClicked, T + 3);

            Assert.AreEqual(3, _journal.Records.Count);
            Assert.IsNull(_journal.FindByClickId("click-1"));
            Assert.IsNotNull(_journal.FindByClickId("click-4"));
        }

        [Test]
        public void Limits_TotalIsCappedAtTwenty()
        {
            for (int i = 0; i < 25; i++)
                Add("click-" + i, IapAttemptJournal.StateStarted, T + i, sku: "sku-" + i);

            Assert.AreEqual(IapHubConfig.MaxOpenAttempts, _journal.Records.Count);
            Assert.IsNull(_journal.FindByClickId("click-0"));
            Assert.IsNotNull(_journal.FindByClickId("click-24"));
        }

        [Test]
        public void ReportedReceipts_SurviveRestart_AndKeepLastTwoHundred()
        {
            for (int i = 0; i < IapHubConfig.MaxReportedReceipts + 5; i++)
                _journal.MarkReceiptReported("receipt-" + i);

            var restarted = new IapAttemptJournal(_storage);

            Assert.AreEqual(IapHubConfig.MaxReportedReceipts, restarted.ReportedReceiptCount);
            Assert.IsFalse(restarted.IsReceiptReported("receipt-0"));
            Assert.IsFalse(restarted.IsReceiptReported("receipt-4"));
            Assert.IsTrue(restarted.IsReceiptReported("receipt-5"));
            Assert.IsTrue(restarted.IsReceiptReported("receipt-204"));
            Assert.IsFalse(restarted.IsReceiptReported(null));
            Assert.IsFalse(restarted.IsReceiptReported(""));
        }

        // --- response -> record ---

        [Test]
        public void FindForResponse_RequestId_WinsOverReceiptSkuAndPendingSku()
        {
            var late = Add("click-late", IapAttemptJournal.StatePending, T, requestId: "req-late");
            Add("click-new", IapAttemptJournal.StateStarted, T + 120000, requestId: "req-new");

            Assert.AreSame(late, _journal.FindForResponse("req-late", Sku, Sku, false));
        }

        [Test]
        public void FindForResponse_ReceiptSku_PicksNewestStartedOrClicked()
        {
            Add("click-pending", IapAttemptJournal.StatePending, T + 500);
            var started = Add("click-started", IapAttemptJournal.StateStarted, T + 100);
            Add("click-old", IapAttemptJournal.StateStarted, T);

            Assert.AreSame(started, _journal.FindForResponse("req-unknown", Sku, null, true));
        }

        [Test]
        public void FindForResponse_PendingSku_OnlyWhenNotForeign_AndOnlyStarted()
        {
            var started = Add("click-started", IapAttemptJournal.StateStarted, T);
            Add("click-clicked", IapAttemptJournal.StateClicked, T + 100);

            Assert.AreSame(started, _journal.FindForResponse(null, null, Sku, false));
            Assert.IsNull(_journal.FindForResponse(null, null, Sku, true));
            Assert.IsNull(_journal.FindForResponse(null, null, "other_sku", false));
        }

        [Test]
        public void FindForResponse_NothingToMatch_ReturnsNull()
        {
            Add("click-1", IapAttemptJournal.StateStarted, T, requestId: "req-1");

            Assert.IsNull(_journal.FindForResponse("req-other", null, null, true));
            Assert.IsNull(_journal.FindForResponse(null, null, null, false));
        }

        [Test]
        public void FindInFlight_ByRequestId_OrNewestStartedWhenNoRequestId()
        {
            var first = Add("click-1", IapAttemptJournal.StateStarted, T, requestId: "req-1");
            var second = Add("click-2", IapAttemptJournal.StateStarted, T + 10);

            Assert.AreSame(first, _journal.FindInFlight("req-1", Sku));
            Assert.IsNull(_journal.FindInFlight("req-unknown", Sku));
            Assert.AreSame(second, _journal.FindInFlight(null, Sku));
            Assert.IsNull(_journal.FindInFlight(null, null));
        }

        // --- receipt -> record: upper bound ---

        [TestCase(IapAttemptJournal.StateStarted)]
        [TestCase(IapAttemptJournal.StateClicked)]
        [TestCase(IapAttemptJournal.StateAwaitingReceipt)]
        public void MatchReceipt_ShortLivedState_TrustedTime_SixtyMinuteWindow(string state)
        {
            // The device clock is a day ahead; the window is measured from the trusted time.
            long trusted = T - Day;
            var record = Add("click-1", state, T, trusted);

            Assert.AreSame(record, Match(trusted + 60 * Minute));
            Assert.IsNull(Match(trusted + 60 * Minute + 1));
        }

        [TestCase(IapAttemptJournal.StateStarted)]
        [TestCase(IapAttemptJournal.StateClicked)]
        [TestCase(IapAttemptJournal.StateAwaitingReceipt)]
        public void MatchReceipt_ShortLivedState_DeviceClock_TwentyFourHourWindow(string state)
        {
            var record = Add("click-1", state, T);

            Assert.AreSame(record, Match(T + 24 * Hour));
            Assert.IsNull(Match(T + 24 * Hour + 1));
        }

        [TestCase(0L)]
        [TestCase(T - Day)]
        public void MatchReceipt_Pending_ThirtyDayWindow(long trusted)
        {
            var record = Add("click-1", IapAttemptJournal.StatePending, T, trusted);
            long start = trusted != 0 ? trusted : T;

            Assert.AreSame(record, Match(start + 30 * Day));
            Assert.IsNull(Match(start + 30 * Day + 1));
        }

        [Test]
        public void MatchReceipt_Failed_SevenDayWindow_OnlyWhenPendingArrivesAsFailed()
        {
            var record = Add("click-1", IapAttemptJournal.StateFailed, T);

            _journal.PendingArrivesAsFailed = true;
            Assert.AreSame(record, Match(T + 7 * Day));
            Assert.IsNull(Match(T + 7 * Day + 1));

            _journal.PendingArrivesAsFailed = false;
            Assert.IsNull(Match(T + 7 * Day));
        }

        [Test]
        public void MatchReceipt_NoCandidate_ReturnsNull()
        {
            Assert.IsNull(Match(T));

            Add("click-1", IapAttemptJournal.StateStarted, T, sku: "other_sku");
            Assert.IsNull(Match(T));
        }

        // --- receipt -> record: lower bound ---

        [TestCase(IapAttemptJournal.StateStarted)]
        [TestCase(IapAttemptJournal.StatePending)]
        [TestCase(IapAttemptJournal.StateFailed)]
        public void MatchReceipt_NotOwnedBefore_HasNoLowerBound(string state)
        {
            var record = Add("click-1", state, T);

            Assert.AreSame(record, Match(T - 365 * Day));
        }

        [TestCase(IapAttemptJournal.StateStarted)]
        [TestCase(IapAttemptJournal.StatePending)]
        [TestCase(IapAttemptJournal.StateFailed)]
        public void MatchReceipt_OwnedBefore_TrustedTime_TenMinuteLowerBound(string state)
        {
            long trusted = T + Day;
            var record = Add("click-1", state, T, trusted, ownedBefore: true);

            Assert.AreSame(record, Match(trusted - 10 * Minute));
            Assert.IsNull(Match(trusted - 10 * Minute - 1));
        }

        [TestCase(IapAttemptJournal.StateStarted)]
        [TestCase(IapAttemptJournal.StatePending)]
        [TestCase(IapAttemptJournal.StateFailed)]
        public void MatchReceipt_OwnedBefore_DeviceClock_TwentyFourHourLowerBound(string state)
        {
            var record = Add("click-1", state, T, ownedBefore: true);

            Assert.AreSame(record, Match(T - 24 * Hour));
            Assert.IsNull(Match(T - 24 * Hour - 1));
        }

        // --- receipt -> record: choice among candidates ---

        [Test]
        public void MatchReceipt_SeveralFit_PicksNewestByStartedTs()
        {
            Add("click-old", IapAttemptJournal.StatePending, T);
            var newest = Add("click-new", IapAttemptJournal.StatePending, T + 2 * Hour);
            Add("click-mid", IapAttemptJournal.StateFailed, T + Hour);

            Assert.AreSame(newest, Match(T + 3 * Hour));
        }

        [Test]
        public void MatchReceipt_NewestOutOfWindow_FallsBackToOlderThatFits()
        {
            var pending = Add("click-pending", IapAttemptJournal.StatePending, T);
            Add("click-started", IapAttemptJournal.StateStarted, T + Hour);

            // Two days later: outside the 24 h window of the started record, inside the pending one.
            Assert.AreSame(pending, Match(T + 2 * Day));
        }

        [Test]
        public void MatchReceipt_InFlightRecord_IsSkippedAndFlagged()
        {
            var inFlight = Add("click-1", IapAttemptJournal.StateStarted, T, requestId: "req-1");

            var match = _journal.MatchReceipt(Sku, T + Minute, null, inFlight, true, out bool skipped);

            Assert.IsNull(match);
            Assert.IsTrue(skipped);
        }

        [Test]
        public void MatchReceipt_ExcludedRecordAndClicked_AreNotCandidates()
        {
            var current = Add("click-current", IapAttemptJournal.StateStarted, T);
            var clicked = Add("click-clicked", IapAttemptJournal.StateClicked, T - Minute);

            Assert.IsNull(_journal.MatchReceipt(Sku, T, current, null, false, out bool skipped));
            Assert.IsFalse(skipped);
            Assert.AreSame(clicked, Match(T, exclude: current, includeClicked: true));
        }

        // --- lifetimes ---

        [Test]
        public void PurgeExpired_WithoutTrustedTime_RemovesNothing()
        {
            Add("click-1", IapAttemptJournal.StateStarted, T);

            Assert.AreEqual(0, _journal.PurgeExpired(T + 365 * Day, 0));
            Assert.AreEqual(1, _journal.Records.Count);
        }

        [TestCase(IapAttemptJournal.StateClicked, 2)]
        [TestCase(IapAttemptJournal.StateStarted, 2)]
        [TestCase(IapAttemptJournal.StateAwaitingReceipt, 2)]
        [TestCase(IapAttemptJournal.StateFailed, 7)]
        [TestCase(IapAttemptJournal.StatePending, 30)]
        public void PurgeExpired_RemovesOnlyAfterLifetime_ByBothClocks(string state, int lifetimeDays)
        {
            Add("click-1", state, T, T);
            long lifetime = lifetimeDays * Day;

            Assert.AreEqual(0, _journal.PurgeExpired(T + lifetime, T + lifetime));
            Assert.AreEqual(0, _journal.PurgeExpired(T + lifetime + 1, T + lifetime), "device clock alone must not expire it");
            Assert.AreEqual(0, _journal.PurgeExpired(T + lifetime, T + lifetime + 1), "trusted time alone must not expire it");
            Assert.AreEqual(1, _journal.PurgeExpired(T + lifetime + 1, T + lifetime + 1));
            Assert.IsEmpty(new IapAttemptJournal(_storage).Records);
        }

        [Test]
        public void PurgeExpired_DeviceClockMovedForward_DoesNotErasePending()
        {
            Add("click-1", IapAttemptJournal.StatePending, T, T);

            // The device clock jumps a year ahead; the trusted time says one day has passed.
            Assert.AreEqual(0, _journal.PurgeExpired(T + 365 * Day, T + Day));
            Assert.IsNotNull(_journal.FindByClickId("click-1"));
        }

        // --- queries ---

        [Test]
        public void HasOpenPending_OnlyPendingOfThatSku_YoungerThanMaxAge()
        {
            Add("click-started", IapAttemptJournal.StateStarted, T);
            Assert.IsFalse(_journal.HasOpenPending(Sku, 3, T, 0));

            Add("click-pending", IapAttemptJournal.StatePending, T);

            Assert.IsTrue(_journal.HasOpenPending(Sku, 3, T + 3 * Day - 1, 0));
            Assert.IsFalse(_journal.HasOpenPending(Sku, 3, T + 3 * Day, 0));
            Assert.IsFalse(_journal.HasOpenPending("other_sku", 3, T, 0));
            Assert.IsFalse(_journal.HasOpenPending(null, 3, T, 0));
        }

        [Test]
        public void HasOpenPending_UsesTrustedTime_WhenBothStampsAreKnown()
        {
            // Tapped with the device clock a day ahead of the real time.
            Add("click-pending", IapAttemptJournal.StatePending, T + Day, T);

            Assert.IsTrue(_journal.HasOpenPending(Sku, 3, T + 10 * Day, T + 2 * Day));
            Assert.IsFalse(_journal.HasOpenPending(Sku, 3, T + Day, T + 3 * Day));
        }

        [Test]
        public void NeedsFrequentReconcile_ByState()
        {
            Assert.IsFalse(_journal.NeedsFrequentReconcile(T));

            var record = Add("click-1", IapAttemptJournal.StateClicked, T);
            Assert.IsFalse(_journal.NeedsFrequentReconcile(T));

            _journal.MarkStarted(record, "req-1", T);
            Assert.IsTrue(_journal.NeedsFrequentReconcile(T + 24 * Hour - 1));
            Assert.IsFalse(_journal.NeedsFrequentReconcile(T + 24 * Hour));

            _journal.SetState(record, IapAttemptJournal.StateAwaitingReceipt, T);
            Assert.IsTrue(_journal.NeedsFrequentReconcile(T + 10 * Day));

            _journal.SetState(record, IapAttemptJournal.StatePending, T);
            Assert.IsTrue(_journal.NeedsFrequentReconcile(T + 10 * Day));

            _journal.SetState(record, IapAttemptJournal.StateFailed, T);
            _journal.PendingArrivesAsFailed = true;
            Assert.IsTrue(_journal.NeedsFrequentReconcile(T + Day));
            _journal.PendingArrivesAsFailed = false;
            Assert.IsFalse(_journal.NeedsFrequentReconcile(T + Day));
        }

        [Test]
        public void Clear_DropsRecordsAndReportedReceipts()
        {
            Add("click-1", IapAttemptJournal.StatePending, T);
            _journal.MarkReceiptReported("receipt-1");

            _journal.Clear();

            var restarted = new IapAttemptJournal(_storage);
            Assert.IsEmpty(restarted.Records);
            Assert.IsFalse(restarted.IsReceiptReported("receipt-1"));
        }
    }
}
