using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace AMZNGoDSDK.Runtime.Tests
{
    /// <summary>
    /// ab_group in the payload builders (SDK 1.1.0). Without a group the five builders that existed
    /// before 1.1.0 produce exactly the old payload; with a group each of them carries ab_group
    /// right before sdk_version. The group is a static field, so it is reset around every test.
    /// </summary>
    public class AnalyticsAbGroupTests
    {
        private const string Group = "iap_hub:iap";
        private const long Ts = 1764000000000L;

        [SetUp]
        public void SetUp() => AnalyticsModule.SetAbGroup(null);

        [TearDown]
        public void TearDown() => AnalyticsModule.SetAbGroup(null);

        private static string Tail(string group)
        {
            return (string.IsNullOrEmpty(group) ? string.Empty : "\"ab_group\":\"" + group + "\",") +
                   "\"sdk_version\":\"" + SdkPackageVersion.Value + "\",\"app_version\":\"" + Application.version + "\"," +
                   "\"ts\":" + Ts + "}";
        }

        // ---------- the five builders, each as (head, json) ----------

        private static string CrossPromoHead =>
            "{\"event_name\":\"cp_click\",\"event_id\":\"evt\",\"paid_app_id\":\"paid.app\"," +
            "\"donor_app_id\":\"donor.app\",\"device_id_hash\":\"hash\",\"placement\":\"interstitial\",";

        private static string CrossPromoJson() => AnalyticsModule.BuildCrossPromoEventJson(
            "cp_click", "paid.app", "donor.app", "hash", Ts, "evt", "interstitial");

        private static string MediationHead =>
            "{\"event_name\":\"mediation_impression\",\"event_id\":\"evt\",\"app_id\":\"com.example.game\"," +
            "\"device_id_hash\":\"hash\",\"network\":\"AppLovin\",\"ad_unit\":\"unit-1\",\"placement\":\"interstitial\"," +
            "\"revenue\":0.0123,\"revenue_precision\":\"publisher_defined\",";

        private static string MediationJson() => AnalyticsModule.BuildMediationEventJson(
            "mediation_impression", "AppLovin", "unit-1", "interstitial", 0.0123, "publisher_defined",
            "com.example.game", "hash", Ts, "evt");

        private static string FirstOpenHead =>
            "{\"event_name\":\"free_first_open\",\"event_id\":\"evt\",\"app_id\":\"com.example.game\"," +
            "\"app_type\":\"free\",\"device_id_hash\":\"hash\",\"console_id\":\"F000042-0\",";

        private static string FirstOpenJson() => AnalyticsModule.BuildFirstOpenJson(
            "free_first_open", "com.example.game", "free", "hash", Ts, "evt", "\"console_id\":\"F000042-0\",");

        private static string IapLinkHead =>
            "{\"event_name\":\"iap_link\",\"event_id\":\"evt\",\"device_id_hash\":\"hash\"," +
            "\"app_id\":\"" + Application.identifier + "\",\"amazon_user_id\":\"user-1\",\"receipt_ids\":[\"r1\",\"r2\"],";

        private static string IapLinkJson() => AnalyticsModule.BuildIapLinkJson(
            "user-1", new List<string> { "r1", "r2" }, "hash", Ts, "evt");

        private static string AttributionHead =>
            "{\"event_name\":\"attribution\",\"event_id\":\"evt\",\"device_id_hash\":\"hash\"," +
            "\"app_id\":\"" + Application.identifier + "\",\"network\":\"net\",\"campaign\":null,\"adgroup\":null," +
            "\"creative\":null,\"tracker_name\":\"tracker\",\"tracker_token\":\"token\",\"cost_amount\":null," +
            "\"cost_currency\":null,";

        private static string AttributionJson() => AnalyticsModule.BuildAttributionJson(
            "net", null, null, null, "tracker", "token", null, null, "hash", Ts, "evt");

        // ---------- without a group: the pre-1.1.0 payload, byte for byte ----------

        [Test]
        public void SetAbGroup_NullOrEmpty_MeansNoGroup()
        {
            Assert.IsNull(AnalyticsModule.AbGroup);

            AnalyticsModule.SetAbGroup(Group);
            Assert.AreEqual(Group, AnalyticsModule.AbGroup);

            AnalyticsModule.SetAbGroup(string.Empty);
            Assert.IsNull(AnalyticsModule.AbGroup);

            AnalyticsModule.SetAbGroup(Group);
            AnalyticsModule.SetAbGroup(null);
            Assert.IsNull(AnalyticsModule.AbGroup);
        }

        [Test]
        public void WithoutGroup_CrossPromo_IsTheOldPayload()
        {
            Assert.AreEqual(CrossPromoHead + Tail(null), CrossPromoJson());
        }

        [Test]
        public void WithoutGroup_Mediation_IsTheOldPayload()
        {
            Assert.AreEqual(MediationHead + Tail(null), MediationJson());
        }

        [Test]
        public void WithoutGroup_FirstOpen_IsTheOldPayload()
        {
            Assert.AreEqual(FirstOpenHead + Tail(null), FirstOpenJson());
        }

        [Test]
        public void WithoutGroup_IapLink_IsTheOldPayload()
        {
            Assert.AreEqual(IapLinkHead + Tail(null), IapLinkJson());
        }

        [Test]
        public void WithoutGroup_Attribution_IsTheOldPayload()
        {
            Assert.AreEqual(AttributionHead + Tail(null), AttributionJson());
        }

        // ---------- with a group: ab_group right before sdk_version, nothing else changes ----------

        [Test]
        public void WithGroup_EveryOldBuilder_CarriesAbGroupBeforeSdkVersion()
        {
            AnalyticsModule.SetAbGroup(Group);

            Assert.AreEqual(CrossPromoHead + Tail(Group), CrossPromoJson());
            Assert.AreEqual(MediationHead + Tail(Group), MediationJson());
            Assert.AreEqual(FirstOpenHead + Tail(Group), FirstOpenJson());
            Assert.AreEqual(IapLinkHead + Tail(Group), IapLinkJson());
            Assert.AreEqual(AttributionHead + Tail(Group), AttributionJson());
        }

        [Test]
        public void GroupRemoved_BuildersReturnToTheOldPayload()
        {
            AnalyticsModule.SetAbGroup(Group);
            AnalyticsModule.SetAbGroup(null);

            Assert.AreEqual(CrossPromoHead + Tail(null), CrossPromoJson());
            Assert.AreEqual(MediationHead + Tail(null), MediationJson());
        }

        // An explicit group wins over the current one; an empty explicit group means "none".
        [Test]
        public void ExplicitGroup_OverridesTheCurrentOne()
        {
            AnalyticsModule.SetAbGroup(Group);

            string other = AnalyticsModule.BuildMediationEventJson(
                "mediation_impression", "AppLovin", "unit-1", "interstitial", 0.0123, "publisher_defined",
                "com.example.game", "hash", Ts, "evt", 0, "iap_hub:store");
            Assert.AreEqual(MediationHead + Tail("iap_hub:store"), other);

            string none = AnalyticsModule.BuildMediationEventJson(
                "mediation_impression", "AppLovin", "unit-1", "interstitial", 0.0123, "publisher_defined",
                "com.example.game", "hash", Ts, "evt", 0, string.Empty);
            Assert.AreEqual(MediationHead + Tail(null), none);
        }

        [Test]
        public void Group_IsEscaped()
        {
            AnalyticsModule.SetAbGroup("a\"b");
            Assert.That(CrossPromoJson(), Does.Contain("\"ab_group\":\"a\\\"b\",\"sdk_version\""));
        }

        // ---------- cross-promo context ----------

        [Test]
        public void CrossPromoContext_WithoutMode_IsTheOldPayload()
        {
            // HasValue is false: the other fields of the context are ignored.
            var context = new CrossPromoEventContext
            {
                ClickId = "click",
                CreativeTitle = "title",
                DonorMiniGame = "mg_robot_merge",
                HubSource = "other",
                HubOpenId = "open",
            };

            string json = AnalyticsModule.BuildCrossPromoEventJson(
                "cp_click", "paid.app", "donor.app", "hash", Ts, "evt", "interstitial", 0, context);

            Assert.AreEqual(CrossPromoHead + Tail(null), json);
        }

        [Test]
        public void CrossPromoContext_CreativeInsideMiniGame_MatchesTheSpecOrder()
        {
            AnalyticsModule.SetAbGroup(Group);
            var context = new CrossPromoEventContext
            {
                Mode = "iap",
                ClickId = "8f14e45f-ceea-467a-9a36-dedd4bea2543",
                CreativeTitle = "IAP Merge Dino 1",
                DonorMiniGame = "mg_robot_merge",
            };

            string json = AnalyticsModule.BuildCrossPromoEventJson(
                "cp_click", "iap:mg_dino_merge", "donor.app", "hash", Ts, "evt", "rewarded", 0, context);

            Assert.AreEqual(
                "{\"event_name\":\"cp_click\",\"event_id\":\"evt\",\"paid_app_id\":\"iap:mg_dino_merge\"," +
                "\"donor_app_id\":\"donor.app\",\"device_id_hash\":\"hash\",\"placement\":\"rewarded\"," +
                "\"mode\":\"iap\",\"click_id\":\"8f14e45f-ceea-467a-9a36-dedd4bea2543\"," +
                "\"creative_title\":\"IAP Merge Dino 1\",\"donor_minigame\":\"mg_robot_merge\"," + Tail(Group),
                json);
        }

        [Test]
        public void CrossPromoContext_HubUnlock_CarriesHubFieldsAndNoCreative()
        {
            var context = new CrossPromoEventContext
            {
                Mode = "iap",
                ClickId = "click-1",
                HubSource = "post_purchase",
                HubOpenId = "open-1",
            };

            string json = AnalyticsModule.BuildCrossPromoEventJson(
                "cp_click", "iap:mg_spin_crusher", "donor.app", "hash", Ts, "evt", "hub", 0, context);

            Assert.AreEqual(
                "{\"event_name\":\"cp_click\",\"event_id\":\"evt\",\"paid_app_id\":\"iap:mg_spin_crusher\"," +
                "\"donor_app_id\":\"donor.app\",\"device_id_hash\":\"hash\",\"placement\":\"hub\"," +
                "\"mode\":\"iap\",\"click_id\":\"click-1\",\"hub_source\":\"post_purchase\",\"hub_open_id\":\"open-1\"," +
                Tail(null),
                json);
        }

        [Test]
        public void CrossPromoContext_BannerBatch_KeepsNBeforeTheContext()
        {
            var context = new CrossPromoEventContext { Mode = "store", CreativeTitle = "Paid Game 2" };

            string json = AnalyticsModule.BuildCrossPromoEventJson(
                "cp_impression", "paid.app", "donor.app", "hash", Ts, "evt", "banner", 12, context, "iap_hub:store");

            Assert.That(json, Does.Contain(
                "\"placement\":\"banner\",\"n\":12,\"mode\":\"store\",\"creative_title\":\"Paid Game 2\"," +
                "\"ab_group\":\"iap_hub:store\",\"sdk_version\""));
        }

        [Test]
        public void CrossPromoContext_ClockBad_IsWrittenAfterTheGroup()
        {
            var context = new CrossPromoEventContext { Mode = "iap", ClickId = "click-1" };

            string json = AnalyticsModule.BuildCrossPromoEventJson(
                "cp_click", "iap:mg", "donor.app", "hash", Ts, "evt", "hub", 0, context, Group, true);

            Assert.That(json, Does.Contain("\"ab_group\":\"" + Group + "\",\"clock_bad\":true,\"sdk_version\""));
        }

        // ---------- together with the identity of an install without a Fire ID (1.0.15) ----------

        // Both descriptions of the session stand before sdk_version: the test group and clock_bad
        // first, then child_profile and install_id right before sdk_version, where 1.0.15 put them.
        [Test]
        public void IdentityContext_IsWrittenAfterTheGroupAndClockBad()
        {
            const string installId = "5e0c2a4f9b7d4c1e8a3f6b2d9c0e1f47";
            AnalyticsModule.SetIdentityContext(true, installId);

            try
            {
                var context = new CrossPromoEventContext { Mode = "iap", ClickId = "click-1" };

                string json = AnalyticsModule.BuildCrossPromoEventJson(
                    "cp_click", "iap:mg", "donor.app", "unattributed", Ts, "evt", "hub", 0, context, Group, true);

                Assert.That(json, Does.EndWith(
                    "\"ab_group\":\"" + Group + "\",\"clock_bad\":true," +
                    "\"child_profile\":true,\"install_id\":\"" + installId + "\"," + Tail(null)));
            }
            finally
            {
                // A static field of the module: the other fixtures expect it empty.
                AnalyticsModule.SetIdentityContext(false, null);
            }
        }
    }
}
