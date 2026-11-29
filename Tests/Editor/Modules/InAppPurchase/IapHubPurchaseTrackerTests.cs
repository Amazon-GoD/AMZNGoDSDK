using System.Collections.Generic;
using NUnit.Framework;

namespace AMZNGoDSDK.Runtime.Tests
{
    /// <summary>
    /// IapHubPurchaseTracker: which cp_iap_purchase_result goes out for each exit of a mini-game purchase and for
    /// each receipt of a reconciliation, how the attempt journal advances, and what the listeners hear. The store
    /// plugin is not involved: answers and receipts are fed as plain values, time and the event queue are fakes.
    /// </summary>
    public class IapHubPurchaseTrackerTests
    {
        private const long T = 1764000000000L;
        private const long Minute = IapHubConfig.MinuteMs;
        private const long Hour = IapHubConfig.HourMs;
        private const long Day = IapHubConfig.DayMs;
        private const string Sku = "mg_dino_merge";
        private const string OtherSku = "mg_robot_merge";
        private const string User = "amzn-user-1";

        private MemoryAttemptStorage _storage;
        private IapAttemptJournal _journal;
        private IapHubPurchaseTracker _tracker;
        private List<IapPurchaseEventData> _starts;
        private List<IapPurchaseEventData> _results;
        private List<IapPurchaseOutcome> _outcomes;
        private long _deviceNow;
        private long _trustedNow;
        private bool _queueAccepts;

        [SetUp]
        public void SetUp()
        {
            _storage = new MemoryAttemptStorage();
            _starts = new List<IapPurchaseEventData>();
            _results = new List<IapPurchaseEventData>();
            _outcomes = new List<IapPurchaseOutcome>();
            _deviceNow = T;
            _trustedNow = 0;
            _queueAccepts = true;
            Restart();
        }

        /// <summary>A new process over the same storage: nothing in memory survives.</summary>
        private void Restart(bool pendingArrivesAsFailed = true)
        {
            _journal = new IapAttemptJournal(_storage) { PendingArrivesAsFailed = pendingArrivesAsFailed };
            _tracker = new IapHubPurchaseTracker(_journal)
            {
                DeviceNowMs = () => _deviceNow,
                TrustedNowMs = () => _trustedNow,
                ResolveMiniGameId = sku => sku == Sku || sku == OtherSku ? sku : null,
                ResolvePriceDisplay = sku => "$1.99",
                ResolvePriceUsd = sku => 1.99f,
                AppstoreSdkMode = () => "SANDBOX",
                SendStart = data =>
                {
                    _starts.Add(data);
                    return _queueAccepts;
                },
                SendResult = data =>
                {
                    _results.Add(data);
                    return _queueAccepts;
                },
                Outcome = outcome => _outcomes.Add(outcome),
            };
        }

        private static IapPurchaseContext Ctx(string clickId, string placement = "interstitial")
        {
            return new IapPurchaseContext
            {
                ClickId = clickId,
                MiniGameId = Sku,
                Placement = placement,
                CreativeTitle = "IAP Merge Dino 1",
                AbGroup = "iap_hub:iap",
            };
        }

        /// <summary>BuyProduct(sku, ctx) up to the successful TryPurchase.</summary>
        private IapAttemptRecord StartAttempt(string clickId, string requestId, string sku = Sku, bool ownedBefore = false)
        {
            var record = _tracker.Begin(sku, Ctx(clickId), ownedBefore);
            _tracker.Started(record, requestId);
            return record;
        }

        private IapPurchaseEventData LastResult => _results[_results.Count - 1];
        private IapPurchaseOutcome LastOutcome => _outcomes[_outcomes.Count - 1];

        // --- start ---

        [Test]
        public void Started_WritesRequestIdAndSendsStartEvent()
        {
            _trustedNow = T + 150;
            var record = StartAttempt("click-1", "req-1");

            Assert.AreEqual(IapAttemptJournal.StateStarted, record.State);
            Assert.AreEqual("req-1", record.RequestId);
            Assert.AreEqual(T + 150, record.StartedTrustedTs);

            Assert.AreEqual(1, _starts.Count);
            var start = _starts[0];
            Assert.AreEqual("click-1", start.ClickId);
            Assert.AreEqual(Sku, start.Sku);
            Assert.AreEqual(Sku, start.MiniGameId);
            Assert.AreEqual("interstitial", start.Placement);
            Assert.AreEqual("IAP Merge Dino 1", start.CreativeTitle);
            Assert.AreEqual("$1.99", start.PriceDisplay);
            Assert.AreEqual(1.99f, start.PriceUsdSdk, 0.0001f);
            Assert.AreEqual("req-1", start.RequestId);
            Assert.AreEqual("SANDBOX", start.AppstoreSdkMode);
            Assert.AreEqual("iap_hub:iap", start.AbGroup);
            Assert.IsNull(start.Result);
            Assert.IsEmpty(_results);
            Assert.IsEmpty(_outcomes);
        }

        // --- blocks ---

        [Test]
        public void Blocked_ReportsReason_ClosesOwnRecord_AndLeavesTheOtherOpenRecordAlone()
        {
            var inProgress = StartAttempt("click-1", "req-1");

            var second = _tracker.Begin(Sku, Ctx("click-2", "hub"), false);
            _tracker.Blocked(second, "purchase_in_progress");

            Assert.AreEqual(1, _results.Count);
            Assert.AreEqual("blocked", LastResult.Result);
            Assert.AreEqual("live", LastResult.Delivery);
            Assert.AreEqual("purchase_in_progress", LastResult.Reason);
            Assert.AreEqual("click-2", LastResult.ClickId);
            Assert.AreEqual("hub", LastResult.Placement);
            Assert.IsNull(LastResult.AmazonStatus);
            Assert.AreEqual(T, LastResult.AttemptTsMs);

            Assert.AreEqual(MiniGamePurchaseOutcome.Blocked, LastOutcome.Result);
            Assert.AreEqual("purchase_in_progress", LastOutcome.Reason);
            Assert.AreEqual("click-2", LastOutcome.Context.ClickId);

            Assert.IsNull(_journal.FindByClickId("click-2"));
            Assert.AreSame(inProgress, _journal.FindByClickId("click-1"));
            Assert.AreEqual(IapAttemptJournal.StateStarted, inProgress.State);
            Assert.AreEqual(1, _starts.Count, "a block sends no start event");
        }

        [Test]
        public void Blocked_QueueRejectsEvent_StillClosesRecordAndTellsListeners()
        {
            _queueAccepts = false;
            var record = _tracker.Begin(Sku, Ctx("click-1"), false);

            _tracker.Blocked(record, "not_initialized");

            Assert.IsEmpty(_journal.Records);
            Assert.AreEqual(MiniGamePurchaseOutcome.Blocked, LastOutcome.Result);
        }

        // --- live answers ---

        [Test]
        public void LiveReceipt_Successful_ReportsSuccessNew_ClosesRecord_MarksReceipt()
        {
            var record = StartAttempt("click-1", "req-1");

            _tracker.LiveReceipt(record, Sku, "SUCCESSFUL", "receipt-1", T + 9000, User);

            Assert.AreEqual(1, _results.Count);
            Assert.AreEqual("success_new", LastResult.Result);
            Assert.AreEqual("live", LastResult.Delivery);
            Assert.IsNull(LastResult.MatchedState);
            Assert.AreEqual("click-1", LastResult.ClickId);
            Assert.AreEqual("receipt-1", LastResult.ReceiptId);
            Assert.AreEqual(T + 9000, LastResult.PurchaseDateMs);
            Assert.AreEqual("SUCCESSFUL", LastResult.AmazonStatus);
            Assert.AreEqual(User, LastResult.AmazonUserId);
            Assert.AreEqual("req-1", LastResult.RequestId);
            Assert.AreEqual("iap_hub:iap", LastResult.AbGroup);

            Assert.AreEqual(MiniGamePurchaseOutcome.SuccessNew, LastOutcome.Result);
            Assert.AreEqual("receipt-1", LastOutcome.ReceiptId);
            Assert.AreEqual("click-1", LastOutcome.Context.ClickId);
            Assert.AreEqual("interstitial", LastOutcome.Context.Placement);

            Assert.IsEmpty(_journal.Records);
            Assert.IsTrue(_journal.IsReceiptReported("receipt-1"));
        }

        [Test]
        public void LiveReceipt_WithoutRecord_MiniGameSku_ReportsSuccessNewWithoutClickId()
        {
            // The game called the plain BuyProduct(sku).
            _tracker.LiveReceipt(null, Sku, "SUCCESSFUL", "receipt-1", T, User);

            Assert.AreEqual("success_new", LastResult.Result);
            Assert.IsNull(LastResult.ClickId);
            Assert.IsNull(LastResult.AbGroup, "no record: the current group is used");
            Assert.AreEqual(Sku, LastResult.MiniGameId);
            Assert.IsNull(LastOutcome.Context);
        }

        [Test]
        public void LiveReceipt_WithoutRecord_OrdinaryProduct_ReportsNothing()
        {
            _tracker.LiveReceipt(null, "coins_pack", "SUCCESSFUL", "receipt-1", T, User);

            Assert.IsEmpty(_results);
            Assert.IsEmpty(_outcomes);
            Assert.IsFalse(_journal.IsReceiptReported("receipt-1"));
        }

        [Test]
        public void LiveWithoutReceipt_NoRecord_IsNotOurAttempt()
        {
            _tracker.LiveWithoutReceipt(null, "FAILED");

            Assert.IsEmpty(_results);
            Assert.IsEmpty(_outcomes);
        }

        [TestCase("INVALID_SKU", "invalid_sku", MiniGamePurchaseOutcome.InvalidSku, null)]
        [TestCase("NOT_SUPPORTED", "not_supported", MiniGamePurchaseOutcome.NotSupported, null)]
        [TestCase("INACTIVE_BASE_SUBSCRIPTION", "error", MiniGamePurchaseOutcome.Error, "unknown_status")]
        public void LiveWithoutReceipt_TerminalStatus_ClosesRecord(string status, string result,
            MiniGamePurchaseOutcome outcome, string reason)
        {
            var record = StartAttempt("click-1", "req-1");

            _tracker.LiveWithoutReceipt(record, status);

            Assert.AreEqual(result, LastResult.Result);
            Assert.AreEqual(status, LastResult.AmazonStatus);
            Assert.AreEqual(reason, LastResult.Reason);
            Assert.AreEqual(outcome, LastOutcome.Result);
            Assert.IsEmpty(_journal.Records);
        }

        [Test]
        public void LiveWithoutReceipt_Failed_KeepsRecordAsFailed_WhilePendingMayArriveAsFailed()
        {
            var record = StartAttempt("click-1", "req-1");

            _tracker.LiveWithoutReceipt(record, "FAILED");

            Assert.AreEqual("failed_or_cancelled", LastResult.Result);
            Assert.AreEqual(MiniGamePurchaseOutcome.FailedOrCancelled, LastOutcome.Result);
            Assert.AreEqual(IapAttemptJournal.StateFailed, _journal.FindByClickId("click-1").State);
        }

        [Test]
        public void LiveWithoutReceipt_Failed_ClosesRecord_WhenPendingArrivesAsPending()
        {
            Restart(pendingArrivesAsFailed: false);
            var record = StartAttempt("click-1", "req-1");

            _tracker.LiveWithoutReceipt(record, "FAILED");

            Assert.AreEqual("failed_or_cancelled", LastResult.Result);
            Assert.IsEmpty(_journal.Records);
        }

        // --- PENDING (waiting for a parent) ---

        [Test]
        public void Pending_ThenApprovalFoundByReconcile_ReportsApprovedLaterWithSameClickId()
        {
            var record = StartAttempt("click-1", "req-1");

            _tracker.LiveWithoutReceipt(record, "PENDING");

            Assert.AreEqual("pending", LastResult.Result);
            Assert.AreEqual("PENDING", LastResult.AmazonStatus);
            Assert.IsNull(LastResult.ReceiptId);
            Assert.AreEqual(MiniGamePurchaseOutcome.Pending, LastOutcome.Result);
            Assert.AreEqual(IapAttemptJournal.StatePending, record.State);

            // The parent approves a day later; the app was restarted in between.
            Restart();
            _deviceNow = T + Day;
            _tracker.ReconcileReceipt(Sku, "receipt-1", T + Day - Hour, User, null);

            Assert.AreEqual(2, _results.Count);
            Assert.AreEqual("approved_later", LastResult.Result);
            Assert.AreEqual("reconcile", LastResult.Delivery);
            Assert.AreEqual("pending", LastResult.MatchedState);
            Assert.AreEqual("click-1", LastResult.ClickId);
            Assert.AreEqual("receipt-1", LastResult.ReceiptId);
            Assert.AreEqual(T + Day - Hour, LastResult.PurchaseDateMs);
            Assert.AreEqual(T, LastResult.AttemptTsMs);
            Assert.AreEqual(User, LastResult.AmazonUserId);
            Assert.IsNull(LastResult.AmazonStatus, "a reconciliation result carries no store status");
            Assert.AreEqual("iap_hub:iap", LastResult.AbGroup);

            Assert.AreEqual(MiniGamePurchaseOutcome.ApprovedLater, LastOutcome.Result);
            Assert.AreEqual("pending", LastOutcome.MatchedState);
            Assert.AreEqual("click-1", LastOutcome.Context.ClickId);
            Assert.IsEmpty(_journal.Records);
        }

        [Test]
        public void LateAnswer_After120Seconds_AndAnotherPurchase_FindsItsRecordByRequestId()
        {
            StartAttempt("click-1", "req-1");

            // The dialog with the parent's PIN is slow; meanwhile another purchase starts.
            _deviceNow = T + 120000;
            StartAttempt("click-2", "req-2", OtherSku);

            // The answer of the first request: foreign for the current purchase, no receipt.
            var found = _tracker.FindForResponse("req-1", null, OtherSku, true);
            Assert.IsNotNull(found);
            Assert.AreEqual("click-1", found.ClickId);

            _tracker.LiveWithoutReceipt(found, "PENDING");

            Assert.AreEqual("pending", LastResult.Result);
            Assert.AreEqual("click-1", LastResult.ClickId);
            Assert.AreEqual(Sku, LastResult.Sku);
            Assert.AreEqual(IapAttemptJournal.StatePending, _journal.FindByClickId("click-1").State);
            Assert.AreEqual(IapAttemptJournal.StateStarted, _journal.FindByClickId("click-2").State);
        }

        [Test]
        public void DeviceClockOneDayAhead_ThenPending_ThenApproval_ReportsApprovedLaterWithSameClickId()
        {
            // The tablet's clock is a day ahead of the real (trusted) time.
            _deviceNow = T + Day;
            _trustedNow = T;
            var record = StartAttempt("click-1", "req-1");
            _tracker.LiveWithoutReceipt(record, "PENDING");

            // Next launch: the purge runs with trusted time and must keep the pending attempt.
            Restart();
            _deviceNow = T + Day + 2 * Hour;
            _trustedNow = T + 2 * Hour;
            Assert.AreEqual(0, _journal.PurgeExpired(_deviceNow, _trustedNow));

            // The store stamps the approval with the real time, a day "before" the device's tap.
            _tracker.ReconcileReceipt(Sku, "receipt-1", T + Hour, User, null);

            Assert.AreEqual("approved_later", LastResult.Result);
            Assert.AreEqual("click-1", LastResult.ClickId);
            Assert.AreEqual("pending", LastResult.MatchedState);
            Assert.AreEqual(T + Day, LastResult.AttemptTsMs);
        }

        [Test]
        public void SecondTablet_FailedRecord_ForeignPurchaseReceipt_ReportsApprovedLaterMatchedFailed()
        {
            var record = StartAttempt("click-1", "req-1");
            _tracker.LiveWithoutReceipt(record, "FAILED");

            // Another tablet of the same account buys the game two days later.
            _tracker.ReconcileReceipt(Sku, "receipt-1", T + 2 * Day, User, null);

            Assert.AreEqual("approved_later", LastResult.Result);
            Assert.AreEqual("failed", LastResult.MatchedState);
            Assert.AreEqual("click-1", LastResult.ClickId);
            Assert.AreEqual(MiniGamePurchaseOutcome.ApprovedLater, LastOutcome.Result);
            Assert.IsEmpty(_journal.Records);
        }

        [Test]
        public void SecondTablet_PendingArrivesAsPending_ForeignPurchaseReceipt_IsOnlyRestored()
        {
            Restart(pendingArrivesAsFailed: false);
            var record = StartAttempt("click-1", "req-1");
            _tracker.LiveWithoutReceipt(record, "FAILED");
            int resultsAfterFailure = _results.Count;

            _tracker.ReconcileReceipt(Sku, "receipt-1", T + 2 * Day, User, null);

            Assert.AreEqual(resultsAfterFailure + 1, _results.Count);
            Assert.AreEqual("restored", LastResult.Result);
            Assert.IsNull(LastResult.ClickId);
            Assert.IsNull(LastResult.AmazonUserId);
        }

        // --- ALREADY_PURCHASED / ALREADY_ENTITLED ---

        [TestCase("ALREADY_PURCHASED")]
        [TestCase("ALREADY_ENTITLED")]
        public void Already_WithoutReceipt_ReportsAlreadyOwned_AndLeavesOtherOpenRecordsToReconcile(string status)
        {
            var pending = StartAttempt("click-old", "req-old");
            _tracker.LiveWithoutReceipt(pending, "PENDING");
            int before = _results.Count;

            _deviceNow = T + Hour;
            var record = StartAttempt("click-1", "req-1");
            _tracker.LiveWithoutReceipt(record, status);

            Assert.AreEqual(before + 1, _results.Count);
            Assert.AreEqual("already_owned", LastResult.Result);
            Assert.AreEqual(status, LastResult.AmazonStatus);
            Assert.AreEqual("click-1", LastResult.ClickId);
            Assert.IsNull(LastResult.ReceiptId);
            Assert.AreEqual(MiniGamePurchaseOutcome.AlreadyOwned, LastOutcome.Result);

            Assert.IsNull(_journal.FindByClickId("click-1"));
            Assert.AreEqual(IapAttemptJournal.StatePending, _journal.FindByClickId("click-old").State);
        }

        [TestCase("ALREADY_PURCHASED")]
        [TestCase("ALREADY_ENTITLED")]
        public void Already_WithReceipt_NoOtherRecord_ReportsRestoredThenAlreadyOwned(string status)
        {
            var record = StartAttempt("click-1", "req-1");

            // Bought long ago on another device of the same account.
            _tracker.LiveReceipt(record, Sku, status, "receipt-1", T - 100 * Day, User);

            Assert.AreEqual(2, _results.Count);

            var restored = _results[0];
            Assert.AreEqual("restored", restored.Result);
            Assert.AreEqual("live", restored.Delivery);
            Assert.IsNull(restored.ClickId);
            Assert.AreEqual("receipt-1", restored.ReceiptId);
            Assert.IsNull(restored.AmazonUserId, "the account id goes only with a sale");
            Assert.AreEqual(MiniGamePurchaseOutcome.Restored, _outcomes[0].Result);
            Assert.IsNull(_outcomes[0].Context);

            var owned = _results[1];
            Assert.AreEqual("already_owned", owned.Result);
            Assert.AreEqual("click-1", owned.ClickId);
            Assert.AreEqual("receipt-1", owned.ReceiptId);
            Assert.AreEqual(status, owned.AmazonStatus);
            Assert.IsNull(owned.AmazonUserId);
            Assert.AreEqual(MiniGamePurchaseOutcome.AlreadyOwned, _outcomes[1].Result);
            Assert.AreEqual("click-1", _outcomes[1].Context.ClickId);

            Assert.IsEmpty(_journal.Records);
            Assert.IsTrue(_journal.IsReceiptReported("receipt-1"));
        }

        [Test]
        public void Already_WithReceipt_WhileAPendingRecordIsOpen_ReportsApprovedLaterByThatRecordFirst()
        {
            // The child asked; the parent approved; no reconciliation yet; the child taps again.
            var pending = StartAttempt("click-old", "req-old");
            _tracker.LiveWithoutReceipt(pending, "PENDING");
            _results.Clear();
            _outcomes.Clear();

            _deviceNow = T + 3 * Hour;
            var record = StartAttempt("click-new", "req-new");
            _tracker.LiveReceipt(record, Sku, "ALREADY_PURCHASED", "receipt-1", T + 2 * Hour, User);

            Assert.AreEqual(2, _results.Count);

            var approved = _results[0];
            Assert.AreEqual("approved_later", approved.Result);
            Assert.AreEqual("live", approved.Delivery);
            Assert.AreEqual("pending", approved.MatchedState);
            Assert.AreEqual("click-old", approved.ClickId);
            Assert.AreEqual("receipt-1", approved.ReceiptId);
            Assert.AreEqual(User, approved.AmazonUserId);

            var owned = _results[1];
            Assert.AreEqual("already_owned", owned.Result);
            Assert.AreEqual("click-new", owned.ClickId);
            Assert.AreEqual("receipt-1", owned.ReceiptId);
            Assert.IsNull(owned.MatchedState);

            Assert.AreEqual(MiniGamePurchaseOutcome.ApprovedLater, _outcomes[0].Result);
            Assert.AreEqual("click-old", _outcomes[0].Context.ClickId);
            Assert.AreEqual(MiniGamePurchaseOutcome.AlreadyOwned, _outcomes[1].Result);
            Assert.IsEmpty(_journal.Records);
        }

        [Test]
        public void Already_WithReceipt_AlreadyReported_ReportsOnlyAlreadyOwned()
        {
            _tracker.ReconcileReceipt(Sku, "receipt-1", T - Day, User, null);
            _results.Clear();

            var record = StartAttempt("click-1", "req-1");
            _tracker.LiveReceipt(record, Sku, "ALREADY_ENTITLED", "receipt-1", T - Day, User);

            Assert.AreEqual(1, _results.Count);
            Assert.AreEqual("already_owned", LastResult.Result);
            Assert.AreEqual("click-1", LastResult.ClickId);
        }

        // --- errors that wait for the receipt ---

        [Test]
        public void SuccessfulWithoutReceipt_ThenReceiptInReconcile_ReportsSuccessNewWithSameClickId()
        {
            var record = StartAttempt("click-1", "req-1");

            _tracker.LiveWithoutReceipt(record, "SUCCESSFUL");

            Assert.AreEqual("error", LastResult.Result);
            Assert.AreEqual("no_receipt", LastResult.Reason);
            Assert.AreEqual(MiniGamePurchaseOutcome.Error, LastOutcome.Result);
            Assert.AreEqual(IapAttemptJournal.StateAwaitingReceipt, record.State);

            _tracker.ReconcileReceipt(Sku, "receipt-1", T + Minute, User, null);

            Assert.AreEqual("success_new", LastResult.Result);
            Assert.AreEqual("reconcile", LastResult.Delivery);
            Assert.AreEqual("awaiting_receipt", LastResult.MatchedState);
            Assert.AreEqual("click-1", LastResult.ClickId);
            Assert.AreEqual(MiniGamePurchaseOutcome.SuccessNew, LastOutcome.Result);
            Assert.IsEmpty(_journal.Records);
        }

        [TestCase("exception")]
        [TestCase("receipt_not_processed")]
        public void LiveError_KeepsRecordAwaitingReceipt(string reason)
        {
            var record = StartAttempt("click-1", "req-1");

            _tracker.LiveError(record, "SUCCESSFUL", reason);

            Assert.AreEqual("error", LastResult.Result);
            Assert.AreEqual(reason, LastResult.Reason);
            Assert.AreEqual(IapAttemptJournal.StateAwaitingReceipt, _journal.FindByClickId("click-1").State);
        }

        // --- the app is killed on the store's dialog ---

        [Test]
        public void KilledOnDialog_NextLaunchReconcile_ReportsSuccessNewMatchedStarted()
        {
            StartAttempt("click-1", "req-1");

            Restart();
            _deviceNow = T + 10 * Minute;
            _tracker.ReconcileReceipt(Sku, "receipt-1", T + Minute, User, null);

            Assert.AreEqual("success_new", LastResult.Result);
            Assert.AreEqual("reconcile", LastResult.Delivery);
            Assert.AreEqual("started", LastResult.MatchedState);
            Assert.AreEqual("click-1", LastResult.ClickId);
            Assert.AreEqual("interstitial", LastResult.Placement);
            Assert.AreEqual("IAP Merge Dino 1", LastResult.CreativeTitle);
            Assert.AreEqual(MiniGamePurchaseOutcome.SuccessNew, LastOutcome.Result);
            Assert.AreEqual("click-1", LastOutcome.Context.ClickId);
        }

        // --- restored ---

        [Test]
        public void Restored_ExactlyOncePerReceipt_AcrossReconcilesAndRestarts()
        {
            _tracker.ReconcileReceipt(Sku, "receipt-1", T - 30 * Day, User, null);
            _tracker.ReconcileReceipt(Sku, "receipt-1", T - 30 * Day, User, null);
            Restart();
            _tracker.ReconcileReceipt(Sku, "receipt-1", T - 30 * Day, User, null);

            Assert.AreEqual(1, _results.Count);
            Assert.AreEqual("restored", LastResult.Result);
            Assert.AreEqual("reconcile", LastResult.Delivery);
            Assert.IsNull(LastResult.ClickId);
            Assert.IsNull(LastResult.MatchedState);
            Assert.IsNull(LastResult.AmazonUserId);
            Assert.IsNull(LastResult.AbGroup);
            Assert.AreEqual(1, _outcomes.Count);
            Assert.AreEqual(MiniGamePurchaseOutcome.Restored, LastOutcome.Result);
            Assert.IsNull(LastOutcome.Context);
        }

        [Test]
        public void Reconcile_ReceiptOfOrdinaryProduct_ReportsNothing()
        {
            _tracker.ReconcileReceipt("coins_pack", "receipt-1", T, User, null);

            Assert.IsEmpty(_results);
        }

        [Test]
        public void Reconcile_ReceiptOutsideEveryWindow_IsRestored_AndStaleRecordsOfTheSkuAreClosed()
        {
            // A valid receipt that predates the attempt by far: the game is owned through another device.
            StartAttempt("click-1", "req-1", ownedBefore: true);

            _tracker.ReconcileReceipt(Sku, "receipt-old", T - 30 * Day, User, null);

            Assert.AreEqual("restored", LastResult.Result);
            Assert.IsNull(LastResult.ClickId);
            Assert.IsEmpty(_journal.Records);
        }

        // --- one receipt, two paths ---

        [Test]
        public void LiveAnswerThenReconcile_ForOneReceipt_GiveOneResult()
        {
            var record = StartAttempt("click-1", "req-1");

            _tracker.LiveReceipt(record, Sku, "SUCCESSFUL", "receipt-1", T + Minute, User);
            _tracker.ReconcileReceipt(Sku, "receipt-1", T + Minute, User, null);

            Assert.AreEqual(1, _results.Count);
            Assert.AreEqual("success_new", LastResult.Result);
            Assert.AreEqual("live", LastResult.Delivery);
            Assert.AreEqual(1, _outcomes.Count);
        }

        [Test]
        public void ReconcileWhilePurchaseInFlight_LeavesTheReceiptToTheLiveAnswer()
        {
            var record = StartAttempt("click-1", "req-1");
            var inFlight = _journal.FindInFlight("req-1", Sku);
            Assert.AreSame(record, inFlight);

            // The reconciliation started on the foreground right after the dialog sees the receipt first.
            _tracker.ReconcileReceipt(Sku, "receipt-1", T + Minute, User, inFlight);

            Assert.IsEmpty(_results, "neither a result for the in-flight attempt nor a false 'restored'");
            Assert.IsFalse(_journal.IsReceiptReported("receipt-1"));

            _tracker.LiveReceipt(record, Sku, "SUCCESSFUL", "receipt-1", T + Minute, User);
            _tracker.ReconcileReceipt(Sku, "receipt-1", T + Minute, User, null);

            Assert.AreEqual(1, _results.Count);
            Assert.AreEqual("success_new", LastResult.Result);
            Assert.AreEqual("live", LastResult.Delivery);
            Assert.AreEqual("click-1", LastResult.ClickId);
        }

        [Test]
        public void ReconcileFirst_ThenLateLiveAnswer_ForOneReceipt_GiveOneResult()
        {
            var record = StartAttempt("click-1", "req-1");

            // The in-flight window is over: the reconciliation claims the receipt.
            _tracker.ReconcileReceipt(Sku, "receipt-1", T + Minute, User, null);
            Assert.AreEqual(1, _results.Count);
            Assert.AreEqual("success_new", LastResult.Result);
            Assert.AreEqual("reconcile", LastResult.Delivery);

            _tracker.LiveReceipt(_tracker.FindForResponse("req-1", Sku, null, false), Sku, "SUCCESSFUL", "receipt-1",
                T + Minute, User);

            Assert.AreEqual(1, _results.Count);
            Assert.AreEqual(1, _outcomes.Count);
            Assert.IsEmpty(_journal.Records);
        }

        // --- the event queue refuses the event ---

        [Test]
        public void ReceiptResult_NotQueued_LeavesRecordAndReceipt_NextReconcileRepeatsIt()
        {
            var record = StartAttempt("click-1", "req-1");

            _queueAccepts = false;
            _tracker.LiveReceipt(record, Sku, "SUCCESSFUL", "receipt-1", T + Minute, User);

            Assert.AreEqual(1, _results.Count, "the event was offered to the queue");
            Assert.IsEmpty(_outcomes, "listeners hear nothing until the event is queued");
            Assert.IsFalse(_journal.IsReceiptReported("receipt-1"));
            Assert.AreEqual(IapAttemptJournal.StateStarted, _journal.FindByClickId("click-1").State);

            _queueAccepts = true;
            _tracker.ReconcileReceipt(Sku, "receipt-1", T + Minute, User, null);

            Assert.AreEqual(2, _results.Count);
            Assert.AreEqual("success_new", LastResult.Result);
            Assert.AreEqual("click-1", LastResult.ClickId);
            Assert.AreEqual(1, _outcomes.Count);
            Assert.IsTrue(_journal.IsReceiptReported("receipt-1"));
            Assert.IsEmpty(_journal.Records);
        }

        [Test]
        public void Restored_NotQueued_IsRepeatedByTheNextReconcile()
        {
            _queueAccepts = false;
            _tracker.ReconcileReceipt(Sku, "receipt-1", T - Day, User, null);
            Assert.IsEmpty(_outcomes);

            _queueAccepts = true;
            _tracker.ReconcileReceipt(Sku, "receipt-1", T - Day, User, null);

            Assert.AreEqual(1, _outcomes.Count);
            Assert.AreEqual(MiniGamePurchaseOutcome.Restored, LastOutcome.Result);
        }

        // --- no_response ---

        [Test]
        public void NoResponse_IsNotTerminal_LateAnswerGivesNormalResultWithSameClickId()
        {
            var record = StartAttempt("click-1", "req-1");

            Assert.IsTrue(_tracker.NoResponse("click-1"));

            Assert.AreEqual("no_response", LastResult.Result);
            Assert.AreEqual("live", LastResult.Delivery);
            Assert.IsNull(LastResult.AmazonStatus);
            Assert.AreEqual("click-1", LastResult.ClickId);
            Assert.AreEqual(MiniGamePurchaseOutcome.NoResponse, LastOutcome.Result);
            Assert.AreEqual(IapAttemptJournal.StateStarted, _journal.FindByClickId("click-1").State);

            _tracker.LiveReceipt(_tracker.FindForResponse("req-1", Sku, null, true), Sku, "SUCCESSFUL", "receipt-1",
                T + 5 * Minute, User);

            Assert.AreEqual("success_new", LastResult.Result);
            Assert.AreEqual("click-1", LastResult.ClickId);
            Assert.AreEqual(record.ClickId, LastOutcome.Context.ClickId);
        }

        [Test]
        public void NoResponse_AfterTheAttemptWasResolved_ReportsNothing()
        {
            var record = StartAttempt("click-1", "req-1");
            _tracker.LiveWithoutReceipt(record, "PENDING");
            int before = _results.Count;

            Assert.IsFalse(_tracker.NoResponse("click-1"));
            Assert.IsFalse(_tracker.NoResponse("click-unknown"));
            Assert.AreEqual(before, _results.Count);
        }

        // --- debug purchases ---

        [Test]
        public void DebugResult_ClosesRecord_EvenWhenTheQueueRejectsTheEvent()
        {
            var record = StartAttempt("click-1", "debug-req");

            _queueAccepts = false;
            _tracker.DebugResult(record, Sku, MiniGamePurchaseOutcome.SuccessNew, "SUCCESSFUL", "debug-receipt", T);

            Assert.AreEqual("success_new", LastResult.Result);
            Assert.AreEqual("debug-receipt", LastResult.ReceiptId);
            Assert.AreEqual(MiniGamePurchaseOutcome.SuccessNew, LastOutcome.Result);
            Assert.AreEqual("click-1", LastOutcome.Context.ClickId);
            Assert.IsEmpty(_journal.Records);
        }

        [Test]
        public void ResultName_CoversEveryOutcome()
        {
            Assert.AreEqual("success_new", IapHubPurchaseTracker.ResultName(MiniGamePurchaseOutcome.SuccessNew));
            Assert.AreEqual("already_owned", IapHubPurchaseTracker.ResultName(MiniGamePurchaseOutcome.AlreadyOwned));
            Assert.AreEqual("pending", IapHubPurchaseTracker.ResultName(MiniGamePurchaseOutcome.Pending));
            Assert.AreEqual("approved_later", IapHubPurchaseTracker.ResultName(MiniGamePurchaseOutcome.ApprovedLater));
            Assert.AreEqual("restored", IapHubPurchaseTracker.ResultName(MiniGamePurchaseOutcome.Restored));
            Assert.AreEqual("failed_or_cancelled", IapHubPurchaseTracker.ResultName(MiniGamePurchaseOutcome.FailedOrCancelled));
            Assert.AreEqual("invalid_sku", IapHubPurchaseTracker.ResultName(MiniGamePurchaseOutcome.InvalidSku));
            Assert.AreEqual("not_supported", IapHubPurchaseTracker.ResultName(MiniGamePurchaseOutcome.NotSupported));
            Assert.AreEqual("blocked", IapHubPurchaseTracker.ResultName(MiniGamePurchaseOutcome.Blocked));
            Assert.AreEqual("error", IapHubPurchaseTracker.ResultName(MiniGamePurchaseOutcome.Error));
            Assert.AreEqual("no_response", IapHubPurchaseTracker.ResultName(MiniGamePurchaseOutcome.NoResponse));
        }
    }
}
