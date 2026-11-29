using System;
using NUnit.Framework;
using UnityEngine;

namespace AMZNGoDSDK.Runtime.Tests
{
    /// <summary>
    /// The synchronous part of the critical events (SDK 1.1.0): the IAP click and both purchase
    /// events are in the queue before the call returns, with the "unattributed" sentinel while
    /// the device id is unknown, and the returned flag tells whether they were queued.
    /// The queue is switched to its in-memory store: PlayerPrefs is never touched. The module's
    /// object is inactive, so no send coroutine starts; the events only sit in the queue.
    /// </summary>
    public class AnalyticsModuleEnqueueTests
    {
        [Serializable]
        private class Payload
        {
            public string event_name;
            public string event_id;
            public string paid_app_id;
            public string device_id_hash;
            public string placement;
            public string mode;
            public string click_id;
            public string hub_source;
            public string hub_open_id;
            public string result;
            public string receipt_id;
            public string ab_group;
            public bool clock_bad;
            public long ts;
        }

        private const string Group = "iap_hub:iap";

        private GameObject _go;
        private AnalyticsModule _module;

        [SetUp]
        public void SetUp()
        {
            AnalyticsEventQueue.UseMemoryStoreForTests(true);
            AnalyticsModule.SetAbGroup(null);
            _module = CreateModule(true);
        }

        [TearDown]
        public void TearDown()
        {
            if (_go != null)
                UnityEngine.Object.DestroyImmediate(_go);
            AnalyticsModule.SetAbGroup(null);
            AnalyticsEventQueue.UseMemoryStoreForTests(false);
        }

        private AnalyticsModule CreateModule(bool enable)
        {
            if (_go != null)
                UnityEngine.Object.DestroyImmediate(_go);

            _go = new GameObject("AnalyticsModuleEnqueueTests");
            _go.SetActive(false);
            var module = _go.AddComponent<AnalyticsModule>();
            module.Construct(enable, "https://backend.invalid", "test-key", AnalyticsAppType.Free, "default.paid.app");
            return module;
        }

        private static CrossPromoEventContext HubClick(string clickId)
        {
            return new CrossPromoEventContext
            {
                Mode = "iap",
                ClickId = clickId,
                HubSource = "home_icon",
                HubOpenId = "open-1",
            };
        }

        [Test]
        public void EnqueueCrossPromoClick_IapClick_IsInTheQueueBeforeItReturns()
        {
            AnalyticsModule.SetAbGroup(Group);

            bool queued = _module.EnqueueCrossPromoClick("iap:mg_dino_merge", "hub", HubClick("click-1"));

            Assert.IsTrue(queued);
            var events = AnalyticsEventQueue.Peek();
            Assert.AreEqual(1, events.Count);
            Assert.IsTrue(AnalyticsEventQueue.IsCritical(events[0]));
            Assert.IsTrue(AnalyticsEventQueue.HasCriticalEvents());

            var p = JsonUtility.FromJson<Payload>(events[0]);
            Assert.AreEqual("cp_click", p.event_name);
            Assert.AreEqual("iap:mg_dino_merge", p.paid_app_id);
            Assert.AreEqual("hub", p.placement);
            Assert.AreEqual("iap", p.mode);
            Assert.AreEqual("click-1", p.click_id);
            Assert.AreEqual("home_icon", p.hub_source);
            Assert.AreEqual("open-1", p.hub_open_id);
            Assert.AreEqual(Group, p.ab_group);
            Assert.AreEqual("unattributed", p.device_id_hash, "the device id is not resolved yet");
            Assert.IsFalse(p.clock_bad);
            Assert.GreaterOrEqual(p.ts, 1577836800000L);
            Assert.AreEqual(32, p.event_id.Length);
            Assert.That(events[0], Does.Contain("\"event_id\":\"" + p.event_id + "\""));
        }

        [Test]
        public void EnqueueCrossPromoClick_TwoClicks_AreBothQueuedInOrder()
        {
            Assert.IsTrue(_module.EnqueueCrossPromoClick("iap:mg_a", "interstitial", HubClick("click-1")));
            Assert.IsTrue(_module.EnqueueCrossPromoClick("iap:mg_b", "rewarded", HubClick("click-2")));

            var events = AnalyticsEventQueue.Peek();
            Assert.AreEqual(2, events.Count);
            Assert.AreEqual("click-1", JsonUtility.FromJson<Payload>(events[0]).click_id);
            Assert.AreEqual("click-2", JsonUtility.FromJson<Payload>(events[1]).click_id);
        }

        // A mini-game is never reported under the default promoted app.
        [Test]
        public void EnqueueCrossPromoClick_IapClickWithoutPaidAppId_IsNotQueued()
        {
            Assert.IsFalse(_module.EnqueueCrossPromoClick(null, "hub", HubClick("click-1")));
            Assert.IsFalse(_module.EnqueueCrossPromoClick(string.Empty, "hub", HubClick("click-1")));

            Assert.AreEqual(0, AnalyticsEventQueue.Peek().Count);
        }

        [Test]
        public void EnqueueCrossPromoClick_AnalyticsDisabled_ReturnsFalseAndQueuesNothing()
        {
            _module = CreateModule(false);

            Assert.IsFalse(_module.EnqueueCrossPromoClick("iap:mg_dino_merge", "hub", HubClick("click-1")));
            Assert.IsFalse(_module.TrackIapPurchaseStart(new IapPurchaseEventData { Sku = "mg" }));
            Assert.IsFalse(_module.TrackIapPurchaseResult(new IapPurchaseEventData { Sku = "mg", ReceiptId = "r1" }));

            Assert.AreEqual(0, AnalyticsEventQueue.Peek().Count);
        }

        [Test]
        public void TrackIapPurchaseStartAndResult_AreQueuedSynchronously()
        {
            var data = new IapPurchaseEventData
            {
                ClickId = "click-1",
                Sku = "mg_dino_merge",
                MiniGameId = "mg_dino_merge",
                Placement = "hub",
                Result = "success_new",
                Delivery = "live",
                ReceiptId = "receipt-1",
                AbGroup = Group,
            };

            Assert.IsTrue(_module.TrackIapPurchaseStart(data));
            Assert.IsTrue(_module.TrackIapPurchaseResult(data));

            var events = AnalyticsEventQueue.Peek();
            Assert.AreEqual(2, events.Count);

            var start = JsonUtility.FromJson<Payload>(events[0]);
            Assert.AreEqual("cp_iap_purchase_start", start.event_name);
            Assert.AreEqual("click-1", start.click_id);
            Assert.AreEqual(Group, start.ab_group);
            Assert.AreEqual("unattributed", start.device_id_hash);
            Assert.That(start.receipt_id, Is.Null.Or.Empty, "a start carries no receipt");

            var result = JsonUtility.FromJson<Payload>(events[1]);
            Assert.AreEqual("cp_iap_purchase_result", result.event_name);
            Assert.AreEqual("success_new", result.result);
            Assert.AreEqual("receipt-1", result.receipt_id);
            Assert.AreEqual(Group, result.ab_group);
            Assert.AreNotEqual(start.event_id, result.event_id);
        }

        [Test]
        public void TrackIapPurchaseResult_NullData_ReturnsFalse()
        {
            Assert.IsFalse(_module.TrackIapPurchaseStart(null));
            Assert.IsFalse(_module.TrackIapPurchaseResult(null));
            Assert.AreEqual(0, AnalyticsEventQueue.Peek().Count);
        }

        [Test]
        public void HubAndMiniGameEvents_AreQueuedAsOrdinaryEvents()
        {
            AnalyticsModule.SetAbGroup(Group);

            _module.TrackHubOpen(new HubOpenEventData { HubOpenId = "open-1", HubSource = "home_icon", CatalogCount = 4 });
            _module.TrackMiniGameEnter(new MiniGamePlayEventData { MiniGameId = "mg", PlayId = "play-1", Owned = true });
            _module.TrackMiniGameExit(new MiniGamePlayEventData
            {
                MiniGameId = "mg",
                PlayId = "play-1",
                DurationSeconds = 30,
                Reason = "app_killed",
                AbGroup = "iap_hub:store",
                TsOverrideMs = 1764000000123L,
            });

            var events = AnalyticsEventQueue.Peek();
            Assert.AreEqual(3, events.Count);
            Assert.IsFalse(AnalyticsEventQueue.HasCriticalEvents());

            Assert.AreEqual("cp_hub_open", JsonUtility.FromJson<Payload>(events[0]).event_name);
            Assert.AreEqual(Group, JsonUtility.FromJson<Payload>(events[0]).ab_group);
            Assert.AreEqual("cp_minigame_enter", JsonUtility.FromJson<Payload>(events[1]).event_name);

            var exit = JsonUtility.FromJson<Payload>(events[2]);
            Assert.AreEqual("cp_minigame_exit", exit.event_name);
            Assert.AreEqual(1764000000123L, exit.ts, "the time of the last pause, not the time of the call");
            Assert.AreEqual("iap_hub:store", exit.ab_group, "the group saved on enter, not the current one");
        }
    }
}
