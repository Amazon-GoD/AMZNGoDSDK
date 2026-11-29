using System;
using System.Globalization;
using System.Threading;
using NUnit.Framework;
using UnityEngine;

namespace AMZNGoDSDK.Runtime.Tests
{
    /// <summary>
    /// Builders of the mini-game events (SDK 1.1.0): cp_iap_purchase_start, cp_iap_purchase_result,
    /// cp_hub_open, cp_minigame_enter, cp_minigame_exit. Field order, optional fields left out when
    /// empty, escaping, the group taken from the event data, and the clock guard.
    /// </summary>
    public class AnalyticsIapHubEventJsonTests
    {
        private const string Group = "iap_hub:iap";
        private const string App = "com.example.game";
        private const long MinTs = 1577836800000L;

        [Serializable]
        private class Payload
        {
            public string event_name;
            public string click_id;
            public string receipt_id;
            public string price_display;
            public string creative_title;
            public string ab_group;
            public bool clock_bad;
            public long ts;
        }

        [SetUp]
        public void SetUp() => AnalyticsModule.SetAbGroup(null);

        [TearDown]
        public void TearDown() => AnalyticsModule.SetAbGroup(null);

        private static string Versions =>
            "\"sdk_version\":\"" + SdkPackageVersion.Value + "\",\"app_version\":\"" + Application.version + "\",";

        // ---------- cp_iap_purchase_start ----------

        [Test]
        public void PurchaseStart_MatchesTheSpecExample()
        {
            var data = new IapPurchaseEventData
            {
                ClickId = "8f14e45f-ceea-467a-9a36-dedd4bea2543",
                Sku = "mg_dino_merge",
                MiniGameId = "mg_dino_merge",
                Placement = "interstitial",
                CreativeTitle = "IAP Merge Dino 1",
                PriceDisplay = "$1.99",
                PriceUsdSdk = 1.99f,
                RequestId = "req-1",
                AppstoreSdkMode = "PRODUCTION",
                AbGroup = Group,
            };

            string json = AnalyticsModule.BuildIapPurchaseStartJson(data, App, "hash", 1764000003200L, "evt", false);

            Assert.AreEqual(
                "{\"event_name\":\"cp_iap_purchase_start\",\"event_id\":\"evt\",\"app_id\":\"com.example.game\"," +
                "\"device_id_hash\":\"hash\",\"click_id\":\"8f14e45f-ceea-467a-9a36-dedd4bea2543\"," +
                "\"sku\":\"mg_dino_merge\",\"minigame_id\":\"mg_dino_merge\",\"placement\":\"interstitial\"," +
                "\"creative_title\":\"IAP Merge Dino 1\",\"price_display\":\"$1.99\",\"price_usd_sdk\":1.99," +
                "\"request_id\":\"req-1\",\"appstore_sdk_mode\":\"PRODUCTION\",\"is_debug\":false," +
                "\"ab_group\":\"iap_hub:iap\"," + Versions + "\"ts\":1764000003200}",
                json);
        }

        [Test]
        public void PurchaseStart_EmptyOptionalFields_AreLeftOut()
        {
            var data = new IapPurchaseEventData
            {
                ClickId = "click-1",
                Sku = "mg_fight_hole",
                MiniGameId = "mg_fight_hole",
                Placement = "hub",
                HubSource = "home_icon",
                HubOpenId = "open-1",
                CreativeTitle = string.Empty,
                PriceUsdSdk = 0f,
            };

            string json = AnalyticsModule.BuildIapPurchaseStartJson(data, App, "unattributed", 1764000003200L, "evt", true);

            Assert.AreEqual(
                "{\"event_name\":\"cp_iap_purchase_start\",\"event_id\":\"evt\",\"app_id\":\"com.example.game\"," +
                "\"device_id_hash\":\"unattributed\",\"click_id\":\"click-1\",\"sku\":\"mg_fight_hole\"," +
                "\"minigame_id\":\"mg_fight_hole\",\"placement\":\"hub\",\"hub_source\":\"home_icon\"," +
                "\"hub_open_id\":\"open-1\",\"appstore_sdk_mode\":\"unknown\",\"is_debug\":true," +
                Versions + "\"ts\":1764000003200}",
                json);
        }

        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        [TestCase(-1f)]
        [TestCase(0f)]
        public void PurchaseStart_PriceNotPositive_HasNoPriceField(float price)
        {
            var data = new IapPurchaseEventData { Sku = "mg", PriceUsdSdk = price };
            string json = AnalyticsModule.BuildIapPurchaseStartJson(data, App, "hash", 1764000003200L, "evt", false);
            Assert.That(json, Does.Not.Contain("price_usd_sdk"));
        }

        [Test]
        public void PurchaseStart_CommaDecimalCulture_StillUsesDot()
        {
            CultureInfo previous = Thread.CurrentThread.CurrentCulture;
            CultureInfo comma;
            try
            {
                comma = new CultureInfo("de-DE");
            }
            catch (CultureNotFoundException)
            {
                Assert.Ignore("de-DE culture is not available on this machine.");
                return;
            }

            try
            {
                Thread.CurrentThread.CurrentCulture = comma;
                var data = new IapPurchaseEventData { Sku = "mg", PriceUsdSdk = 2.49f };
                string json = AnalyticsModule.BuildIapPurchaseStartJson(data, App, "hash", 1764000003200L, "evt", false);
                Assert.That(json, Does.Contain("\"price_usd_sdk\":2.49,"));
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = previous;
            }
        }

        // ---------- cp_iap_purchase_result ----------

        [Test]
        public void PurchaseResult_Success_MatchesTheSpecExample()
        {
            var data = new IapPurchaseEventData
            {
                Result = "success_new",
                Delivery = "live",
                Sku = "mg_dino_merge",
                MiniGameId = "mg_dino_merge",
                ClickId = "8f14e45f-ceea-467a-9a36-dedd4bea2543",
                ReceiptId = "receipt-1",
                PurchaseDateMs = 1764000009000L,
                AmazonStatus = "SUCCESSFUL",
                AmazonUserId = "amzn-user",
                Placement = "interstitial",
                CreativeTitle = "IAP Merge Dino 1",
                PriceDisplay = "$1.99",
                PriceUsdSdk = 1.99f,
                AttemptTsMs = 1764000003000L,
                AppstoreSdkMode = "PRODUCTION",
                RequestId = "req-1", // start only: a result does not carry it
                AbGroup = Group,
            };

            string json = AnalyticsModule.BuildIapPurchaseResultJson(data, App, "hash", 1764000009500L, "evt", false);

            Assert.AreEqual(
                "{\"event_name\":\"cp_iap_purchase_result\",\"event_id\":\"evt\",\"app_id\":\"com.example.game\"," +
                "\"device_id_hash\":\"hash\",\"result\":\"success_new\",\"delivery\":\"live\",\"sku\":\"mg_dino_merge\"," +
                "\"minigame_id\":\"mg_dino_merge\",\"click_id\":\"8f14e45f-ceea-467a-9a36-dedd4bea2543\"," +
                "\"receipt_id\":\"receipt-1\",\"purchase_date\":1764000009000,\"amazon_status\":\"SUCCESSFUL\"," +
                "\"amazon_user_id\":\"amzn-user\",\"placement\":\"interstitial\",\"creative_title\":\"IAP Merge Dino 1\"," +
                "\"price_display\":\"$1.99\",\"price_usd_sdk\":1.99,\"attempt_ts\":1764000003000," +
                "\"appstore_sdk_mode\":\"PRODUCTION\",\"is_debug\":false,\"ab_group\":\"iap_hub:iap\"," +
                Versions + "\"ts\":1764000009500}",
                json);
        }

        [Test]
        public void PurchaseResult_Blocked_MatchesTheSpecExample()
        {
            var data = new IapPurchaseEventData
            {
                Result = "blocked",
                Delivery = "live",
                Sku = "mg_fight_hole",
                MiniGameId = "mg_fight_hole",
                ClickId = "click-2",
                Reason = "purchase_in_progress",
                Placement = "hub",
                HubSource = "home_icon",
                HubOpenId = "open-2",
                AttemptTsMs = 1764000030000L,
                AppstoreSdkMode = "PRODUCTION",
                AbGroup = Group,
            };

            string json = AnalyticsModule.BuildIapPurchaseResultJson(data, App, "hash", 1764000030050L, "evt", false);

            Assert.AreEqual(
                "{\"event_name\":\"cp_iap_purchase_result\",\"event_id\":\"evt\",\"app_id\":\"com.example.game\"," +
                "\"device_id_hash\":\"hash\",\"result\":\"blocked\",\"delivery\":\"live\",\"sku\":\"mg_fight_hole\"," +
                "\"minigame_id\":\"mg_fight_hole\",\"click_id\":\"click-2\",\"reason\":\"purchase_in_progress\"," +
                "\"placement\":\"hub\",\"hub_source\":\"home_icon\",\"hub_open_id\":\"open-2\"," +
                "\"attempt_ts\":1764000030000,\"appstore_sdk_mode\":\"PRODUCTION\",\"is_debug\":false," +
                "\"ab_group\":\"iap_hub:iap\"," + Versions + "\"ts\":1764000030050}",
                json);
        }

        [Test]
        public void PurchaseResult_Reconcile_CarriesMatchedStateAfterDelivery()
        {
            var data = new IapPurchaseEventData
            {
                Result = "approved_later",
                Delivery = "reconcile",
                MatchedState = "pending",
                Sku = "mg_dino_merge",
                ReceiptId = "receipt-1",
            };

            string json = AnalyticsModule.BuildIapPurchaseResultJson(data, App, "hash", 1764000009500L, "evt", false);

            Assert.That(json, Does.Contain(
                "\"result\":\"approved_later\",\"delivery\":\"reconcile\",\"matched_state\":\"pending\",\"sku\":\"mg_dino_merge\","));
            Assert.That(json, Does.Not.Contain("amazon_user_id"), "written only when the caller supplies it");
            Assert.That(json, Does.Not.Contain("purchase_date"));
            Assert.That(json, Does.Not.Contain("attempt_ts"));
        }

        // The group of a result comes from the attempt journal: null means "the current one",
        // an empty string means "none", anything else is used as is.
        [Test]
        public void PurchaseResult_Group_ComesFromTheData()
        {
            AnalyticsModule.SetAbGroup("iap_hub:store");
            var data = new IapPurchaseEventData { Result = "restored", Delivery = "reconcile", Sku = "mg" };

            data.AbGroup = null;
            Assert.AreEqual("iap_hub:store",
                JsonUtility.FromJson<Payload>(AnalyticsModule.BuildIapPurchaseResultJson(data, App, "h", MinTs, "e", false)).ab_group);

            data.AbGroup = Group;
            Assert.AreEqual(Group,
                JsonUtility.FromJson<Payload>(AnalyticsModule.BuildIapPurchaseResultJson(data, App, "h", MinTs, "e", false)).ab_group);

            data.AbGroup = string.Empty;
            Assert.That(AnalyticsModule.BuildIapPurchaseResultJson(data, App, "h", MinTs, "e", false),
                Does.Not.Contain("ab_group"));
        }

        [Test]
        public void PurchaseResult_ClockBad_IsWrittenBeforeTheVersions()
        {
            var data = new IapPurchaseEventData { Result = "success_new", Delivery = "live", Sku = "mg", AbGroup = Group };

            string json = AnalyticsModule.BuildIapPurchaseResultJson(data, App, "hash", MinTs, "evt", false, true);

            Assert.That(json, Does.Contain("\"ab_group\":\"iap_hub:iap\",\"clock_bad\":true,\"sdk_version\""));
            Assert.IsTrue(JsonUtility.FromJson<Payload>(json).clock_bad);

            string good = AnalyticsModule.BuildIapPurchaseResultJson(data, App, "hash", MinTs, "evt", false);
            Assert.That(good, Does.Not.Contain("clock_bad"));
        }

        // receipt_id, click_id and price_display arrive from outside (Amazon, the store's locale):
        // quotes, backslashes, control characters and non-ASCII text must survive the round trip.
        [Test]
        public void PurchaseEvents_SpecialAndNonAsciiCharacters_AreEscaped()
        {
            string receiptId = "q\"1\\2\nчек№é";   // quote, backslash, newline, Cyrillic, №, é
            string clickId = "клик-✓\t\"x\"";       // Cyrillic, check mark, tab, quotes
            string price = "1 990,00 ₽ / €1,99 / ￥120"; // nbsp, ₽, €, fullwidth ¥
            string title = "ダイノ \"Merge\"";                    // Katakana and quotes

            var data = new IapPurchaseEventData
            {
                Result = "success_new",
                Delivery = "live",
                Sku = "mg",
                ClickId = clickId,
                ReceiptId = receiptId,
                PriceDisplay = price,
                CreativeTitle = title,
            };

            foreach (string json in new[]
                     {
                         AnalyticsModule.BuildIapPurchaseResultJson(data, App, "hash", MinTs, "evt", false),
                         AnalyticsModule.BuildIapPurchaseStartJson(data, App, "hash", MinTs, "evt", false),
                     })
            {
                Assert.That(json, Does.Not.Contain("\n"), json);
                Assert.That(json, Does.Not.Contain("\t"), json);

                var p = JsonUtility.FromJson<Payload>(json);
                Assert.IsNotNull(p, json);
                Assert.AreEqual(clickId, p.click_id);
                Assert.AreEqual(price, p.price_display);
                Assert.AreEqual(title, p.creative_title);
                Assert.AreEqual(MinTs, p.ts);
            }

            var result = JsonUtility.FromJson<Payload>(
                AnalyticsModule.BuildIapPurchaseResultJson(data, App, "hash", MinTs, "evt", false));
            Assert.AreEqual(receiptId, result.receipt_id);
        }

        [Test]
        public void CrossPromoClick_ClickIdWithSpecialCharacters_IsEscaped()
        {
            string clickId = "клик \"1\"\\";
            var context = new CrossPromoEventContext { Mode = "iap", ClickId = clickId };

            string json = AnalyticsModule.BuildCrossPromoEventJson(
                "cp_click", "iap:mg", "donor", "hash", MinTs, "evt", "hub", 0, context);

            Assert.AreEqual(clickId, JsonUtility.FromJson<Payload>(json).click_id);
        }

        // ---------- cp_hub_open ----------

        [Test]
        public void HubOpen_MatchesTheSpecExample()
        {
            AnalyticsModule.SetAbGroup(Group);
            var data = new HubOpenEventData
            {
                HubOpenId = "3c9a1e52-7b4d-4f0e-a8c6-2d5e9f1b0a73",
                HubSource = "post_purchase",
                MiniGameId = "mg_dino_merge",
                ClickId = "click-1",
                OwnedCount = 1,
                CatalogCount = 4,
            };

            string json = AnalyticsModule.BuildHubOpenJson(data, App, "hash", 1764000011000L, "evt");

            Assert.AreEqual(
                "{\"event_name\":\"cp_hub_open\",\"event_id\":\"evt\",\"app_id\":\"com.example.game\"," +
                "\"device_id_hash\":\"hash\",\"hub_open_id\":\"3c9a1e52-7b4d-4f0e-a8c6-2d5e9f1b0a73\"," +
                "\"hub_source\":\"post_purchase\",\"minigame_id\":\"mg_dino_merge\",\"click_id\":\"click-1\"," +
                "\"owned_count\":1,\"catalog_count\":4,\"ab_group\":\"iap_hub:iap\"," +
                Versions + "\"ts\":1764000011000}",
                json);
        }

        [Test]
        public void HubOpen_FromTheHomeIcon_HasNoPurchaseFieldsAndKeepsZeroCounts()
        {
            var data = new HubOpenEventData { HubOpenId = "open-1", HubSource = "home_icon" };

            string json = AnalyticsModule.BuildHubOpenJson(data, App, "hash", 1764000011000L, "evt");

            Assert.AreEqual(
                "{\"event_name\":\"cp_hub_open\",\"event_id\":\"evt\",\"app_id\":\"com.example.game\"," +
                "\"device_id_hash\":\"hash\",\"hub_open_id\":\"open-1\",\"hub_source\":\"home_icon\"," +
                "\"owned_count\":0,\"catalog_count\":0," + Versions + "\"ts\":1764000011000}",
                json);
        }

        // ---------- cp_minigame_enter / cp_minigame_exit ----------

        [Test]
        public void MiniGameEnter_MatchesTheSpecExample()
        {
            var data = new MiniGamePlayEventData
            {
                MiniGameId = "mg_dino_merge",
                PlayId = "0b6c2f8e-1d4a-4c7b-9e2a-5f3d8c1b7a90",
                Owned = true,
                AbGroup = Group,
                DurationSeconds = 99, // exit only
                Reason = "exit",      // exit only
            };

            string json = AnalyticsModule.BuildMiniGameEnterJson(data, App, "hash", 1764000088000L, "evt");

            Assert.AreEqual(
                "{\"event_name\":\"cp_minigame_enter\",\"event_id\":\"evt\",\"app_id\":\"com.example.game\"," +
                "\"device_id_hash\":\"hash\",\"minigame_id\":\"mg_dino_merge\"," +
                "\"play_id\":\"0b6c2f8e-1d4a-4c7b-9e2a-5f3d8c1b7a90\",\"owned\":true,\"ab_group\":\"iap_hub:iap\"," +
                Versions + "\"ts\":1764000088000}",
                json);
        }

        [Test]
        public void MiniGameExit_MatchesTheSpecExample()
        {
            // The current group differs: an exit sent after the app was killed carries the saved one.
            AnalyticsModule.SetAbGroup("iap_hub:store");
            var data = new MiniGamePlayEventData
            {
                MiniGameId = "mg_dino_merge",
                PlayId = "0b6c2f8e-1d4a-4c7b-9e2a-5f3d8c1b7a90",
                DurationSeconds = 312,
                Reason = "app_killed",
                AbGroup = Group,
                Owned = true, // enter only
            };

            string json = AnalyticsModule.BuildMiniGameExitJson(data, App, "hash", 1764000400000L, "evt");

            Assert.AreEqual(
                "{\"event_name\":\"cp_minigame_exit\",\"event_id\":\"evt\",\"app_id\":\"com.example.game\"," +
                "\"device_id_hash\":\"hash\",\"minigame_id\":\"mg_dino_merge\"," +
                "\"play_id\":\"0b6c2f8e-1d4a-4c7b-9e2a-5f3d8c1b7a90\",\"duration_s\":312,\"reason\":\"app_killed\"," +
                "\"ab_group\":\"iap_hub:iap\"," + Versions + "\"ts\":1764000400000}",
                json);
        }

        // ---------- clock guard ----------

        [Test]
        public void ResolveCriticalTimestamp_GoodClock_IsUsedAsIs()
        {
            long ts = AnalyticsModule.ResolveCriticalTimestamp(1764000000000L, 1764000005000L, 1764000009000L, out bool clockBad);

            Assert.AreEqual(1764000000000L, ts);
            Assert.IsFalse(clockBad);
        }

        [Test]
        public void ResolveCriticalTimestamp_BadClock_PrefersTrustedTime()
        {
            long ts = AnalyticsModule.ResolveCriticalTimestamp(1000L, 1764000005000L, 1764000009000L, out bool clockBad);

            Assert.AreEqual(1764000005000L, ts);
            Assert.IsTrue(clockBad);
        }

        [Test]
        public void ResolveCriticalTimestamp_BadClockWithoutTrustedTime_UsesThePurchaseDate()
        {
            long ts = AnalyticsModule.ResolveCriticalTimestamp(1000L, 0L, 1764000009000L, out bool clockBad);

            Assert.AreEqual(1764000009000L, ts);
            Assert.IsTrue(clockBad);
        }

        [TestCase(0L, 0L)]
        [TestCase(5000L, 0L)]
        [TestCase(0L, 5000L)]
        public void ResolveCriticalTimestamp_BadClockAndNothingElse_FallsBackToTheStartOf2020(long trusted, long purchaseDate)
        {
            long ts = AnalyticsModule.ResolveCriticalTimestamp(1000L, trusted, purchaseDate, out bool clockBad);

            Assert.AreEqual(MinTs, ts);
            Assert.IsTrue(clockBad);
        }
    }
}
