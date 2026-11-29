using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace AMZNGoDSDK.Runtime.Tests
{
    /// <summary>
    /// Banner batches and the fields of SDK 1.1.0: Mode, CreativeTitle, DonorMiniGame and AbGroup
    /// are stored in the batch and are part of its key, so impressions of different test groups
    /// and mini-games never merge; a buffer saved before 1.1.0 restores with empty strings; the
    /// event is built from the batch, not from the current state.
    /// </summary>
    public class BannerImpressionBatchContextTests
    {
        private const long DayMs = 86400000L;
        private const long Base = 19000L * DayMs + 3600000L; // 01:00 UTC, far from both day edges
        private const string Hash = "hash-a";
        private const string GroupIap = "iap_hub:iap";
        private const string GroupStore = "iap_hub:store";

        [SetUp]
        public void SetUp() => AnalyticsModule.SetAbGroup(null);

        [TearDown]
        public void TearDown() => AnalyticsModule.SetAbGroup(null);

        // ---------- the key ----------

        [Test]
        public void AddCrossPromo_DifferentGroups_DoNotMerge()
        {
            var batcher = new BannerImpressionBatcher();
            batcher.AddCrossPromo(Hash, "paid1", Base, null, null, null, GroupIap);
            batcher.AddCrossPromo(Hash, "paid1", Base + 8000, null, null, null, GroupStore);
            batcher.AddCrossPromo(Hash, "paid1", Base + 16000, null, null, null, null);
            batcher.AddCrossPromo(Hash, "paid1", Base + 24000, null, null, null, GroupIap);

            Assert.AreEqual(3, batcher.Count);
            var snap = batcher.Snapshot();
            Assert.AreEqual(GroupIap, snap[0].AbGroup);
            Assert.AreEqual(2, snap[0].N);
            Assert.AreEqual(GroupStore, snap[1].AbGroup);
            Assert.AreEqual(1, snap[1].N);
            Assert.AreEqual(string.Empty, snap[2].AbGroup);
            Assert.AreEqual(1, snap[2].N);
        }

        [Test]
        public void AddMediation_DifferentGroups_DoNotMerge()
        {
            var batcher = new BannerImpressionBatcher();
            batcher.AddMediation(Hash, "net", "unit", "exact", 0.01, Base, GroupIap);
            batcher.AddMediation(Hash, "net", "unit", "exact", 0.01, Base + 1000, GroupStore);
            batcher.AddMediation(Hash, "net", "unit", "exact", 0.01, Base + 2000, GroupIap);

            Assert.AreEqual(2, batcher.Count);
            var snap = batcher.Snapshot();
            Assert.AreEqual(GroupIap, snap[0].AbGroup);
            Assert.AreEqual(2, snap[0].N);
            Assert.AreEqual(GroupStore, snap[1].AbGroup);
            Assert.AreEqual(1, snap[1].N);
        }

        [Test]
        public void AddCrossPromo_DifferentModeTitleOrDonor_DoNotMerge()
        {
            var batcher = new BannerImpressionBatcher();
            batcher.AddCrossPromo(Hash, "iap:mg", Base, "iap", "Title 1", null, GroupIap);
            batcher.AddCrossPromo(Hash, "iap:mg", Base, "store", "Title 1", null, GroupIap);
            batcher.AddCrossPromo(Hash, "iap:mg", Base, "iap", "Title 2", null, GroupIap);
            batcher.AddCrossPromo(Hash, "iap:mg", Base, "iap", "Title 1", "mg_robot_merge", GroupIap);
            Assert.AreEqual(4, batcher.Count);

            // The same four keys again: every impression finds its own batch.
            batcher.AddCrossPromo(Hash, "iap:mg", Base + 8000, "iap", "Title 1", null, GroupIap);
            batcher.AddCrossPromo(Hash, "iap:mg", Base + 8000, "store", "Title 1", null, GroupIap);
            batcher.AddCrossPromo(Hash, "iap:mg", Base + 8000, "iap", "Title 2", null, GroupIap);
            batcher.AddCrossPromo(Hash, "iap:mg", Base + 8000, "iap", "Title 1", "mg_robot_merge", GroupIap);

            Assert.AreEqual(4, batcher.Count);
            foreach (var batch in batcher.Snapshot())
                Assert.AreEqual(2, batch.N);
        }

        [Test]
        public void AddCrossPromo_ContextFields_AreStoredInTheBatch()
        {
            var batcher = new BannerImpressionBatcher();
            batcher.AddCrossPromo(Hash, "iap:mg", Base, "iap", "Title 1", "mg_robot_merge", GroupIap);

            var batch = batcher.Snapshot()[0];
            Assert.AreEqual("iap", batch.Mode);
            Assert.AreEqual("Title 1", batch.CreativeTitle);
            Assert.AreEqual("mg_robot_merge", batch.DonorMiniGame);
            Assert.AreEqual(GroupIap, batch.AbGroup);
        }

        // The pre-1.1.0 overloads are "no context, no group" and share a batch with explicit nulls and "".
        [Test]
        public void OldOverloads_MergeWithEmptyContext()
        {
            var batcher = new BannerImpressionBatcher();
            batcher.AddCrossPromo(Hash, "paid1", Base);
            batcher.AddCrossPromo(Hash, "paid1", Base + 8000, null, null, null, null);
            batcher.AddCrossPromo(Hash, "paid1", Base + 16000, string.Empty, string.Empty, string.Empty, string.Empty);
            batcher.AddMediation(Hash, "net", "unit", "exact", 0.01, Base);
            batcher.AddMediation(Hash, "net", "unit", "exact", 0.01, Base + 1000, null);
            batcher.AddMediation(Hash, "net", "unit", "exact", 0.01, Base + 2000, string.Empty);

            Assert.AreEqual(2, batcher.Count);
            var snap = batcher.Snapshot();
            Assert.AreEqual(3, snap[0].N);
            Assert.AreEqual(3, snap[1].N);
            Assert.AreEqual(string.Empty, snap[0].Mode);
            Assert.AreEqual(string.Empty, snap[0].CreativeTitle);
            Assert.AreEqual(string.Empty, snap[0].DonorMiniGame);
            Assert.AreEqual(string.Empty, snap[0].AbGroup);
            Assert.AreEqual(string.Empty, snap[1].AbGroup);
        }

        [Test]
        public void BindIdentity_UnboundBatchesOfDifferentGroups_StaySeparate()
        {
            var batcher = new BannerImpressionBatcher();
            batcher.AddCrossPromo(Hash, "paid1", Base, null, null, null, GroupIap);
            batcher.AddCrossPromo(null, "paid1", Base + 1000, null, null, null, GroupStore);
            batcher.AddCrossPromo(null, "paid1", Base + 2000, null, null, null, GroupIap);

            Assert.IsTrue(batcher.BindIdentity(Hash));

            Assert.AreEqual(2, batcher.Count);
            foreach (var batch in batcher.Snapshot())
            {
                Assert.AreEqual(Hash, batch.DeviceIdHash);
                Assert.AreEqual(batch.AbGroup == GroupIap ? 2 : 1, batch.N);
            }
        }

        // ---------- restoring a buffer saved before 1.1.0 ----------

        [Test]
        public void Restore_BatchWithoutNewFields_GetsEmptyStrings()
        {
            var old = new BannerImpressionBatch
            {
                EventName = BannerImpressionBatcher.CrossPromoEventName,
                DeviceIdHash = Hash,
                PaidAppId = "paid1",
                FirstTs = Base,
                N = 4,
            };
            Assert.IsNull(old.Mode);
            Assert.IsNull(old.AbGroup);

            var batcher = new BannerImpressionBatcher();
            Assert.AreEqual(0, batcher.Restore(new List<BannerImpressionBatch> { old }, "session", 0L));

            var batch = batcher.Snapshot()[0];
            Assert.AreEqual(string.Empty, batch.Mode);
            Assert.AreEqual(string.Empty, batch.CreativeTitle);
            Assert.AreEqual(string.Empty, batch.DonorMiniGame);
            Assert.AreEqual(string.Empty, batch.AbGroup);
        }

        // The JSON an older SDK wrote to PlayerPrefs has no Mode / CreativeTitle / DonorMiniGame / AbGroup keys.
        [Test]
        public void Restore_JsonSavedByAnOlderSdk_RestoresAndKeepsMerging()
        {
            string saved =
                "{\"EventName\":\"cp_impression\",\"DeviceIdHash\":\"hash-a\",\"PaidAppId\":\"paid1\",\"Network\":\"\"," +
                "\"AdUnit\":\"\",\"RevenuePrecision\":\"\",\"RevenueKnown\":false,\"FirstTs\":" + Base + ",\"N\":4," +
                "\"RevenuePicoUsd\":0}";
            var old = JsonUtility.FromJson<BannerImpressionBatch>(saved);
            Assert.IsNotNull(old);
            Assert.AreEqual(4, old.N);

            var batcher = new BannerImpressionBatcher();
            Assert.AreEqual(0, batcher.Restore(new List<BannerImpressionBatch> { old }, "session", 0L));
            // A new impression without a group belongs to the same batch; one with a group does not.
            batcher.AddCrossPromo(Hash, "paid1", Base + 8000, null, null, null, null);
            batcher.AddCrossPromo(Hash, "paid1", Base + 16000, null, null, null, GroupIap);

            Assert.AreEqual(2, batcher.Count);
            var snap = batcher.Snapshot();
            Assert.AreEqual(5, snap[0].N);
            Assert.AreEqual(string.Empty, snap[0].AbGroup);
            Assert.AreEqual(string.Empty, snap[0].Mode);
            Assert.AreEqual(1, snap[1].N);

            string json = AnalyticsModule.BuildBannerBatchJson(snap[0], "evt");
            Assert.That(json, Does.Not.Contain("ab_group"));
            Assert.That(json, Does.Not.Contain("\"mode\""));
            Assert.That(json, Does.Contain("\"placement\":\"banner\",\"n\":5,\"sdk_version\""));
        }

        // ---------- the event is built from the batch ----------

        [Test]
        public void BuildBannerBatchJson_CrossPromo_UsesTheFieldsOfTheBatch()
        {
            // The group changed after the impressions were counted.
            AnalyticsModule.SetAbGroup(GroupStore);
            var batcher = new BannerImpressionBatcher();
            batcher.AddCrossPromo(Hash, "iap:mg_dino_merge", Base, "iap", "IAP Merge Dino 1", "mg_robot_merge", GroupIap);
            batcher.AddCrossPromo(Hash, "iap:mg_dino_merge", Base + 8000, "iap", "IAP Merge Dino 1", "mg_robot_merge", GroupIap);

            string json = AnalyticsModule.BuildBannerBatchJson(batcher.Snapshot()[0], "evt");

            Assert.AreEqual(
                "{\"event_name\":\"cp_impression\",\"event_id\":\"evt\",\"paid_app_id\":\"iap:mg_dino_merge\"," +
                "\"donor_app_id\":\"" + Application.identifier + "\",\"device_id_hash\":\"hash-a\"," +
                "\"placement\":\"banner\",\"n\":2,\"mode\":\"iap\",\"creative_title\":\"IAP Merge Dino 1\"," +
                "\"donor_minigame\":\"mg_robot_merge\",\"ab_group\":\"iap_hub:iap\"," +
                "\"sdk_version\":\"" + SdkPackageVersion.Value + "\",\"app_version\":\"" + Application.version + "\"," +
                "\"ts\":" + Base + "}",
                json);
        }

        [Test]
        public void BuildBannerBatchJson_BatchWithoutGroup_IgnoresTheCurrentGroup()
        {
            AnalyticsModule.SetAbGroup(GroupIap);
            var batcher = new BannerImpressionBatcher();
            batcher.AddCrossPromo(Hash, "paid1", Base);
            batcher.AddMediation(Hash, "net", "unit", "exact", 0.01, Base);

            foreach (var batch in batcher.Snapshot())
                Assert.That(AnalyticsModule.BuildBannerBatchJson(batch, "evt"), Does.Not.Contain("ab_group"));
        }

        [Test]
        public void BuildBannerBatchJson_Mediation_CarriesTheGroupOfTheBatch()
        {
            AnalyticsModule.SetAbGroup(GroupStore);
            var batcher = new BannerImpressionBatcher();
            batcher.AddMediation(Hash, "net", "unit", "exact", 0.01, Base, GroupIap);

            string json = AnalyticsModule.BuildBannerBatchJson(batcher.Snapshot()[0], "evt");

            Assert.That(json, Does.Contain("\"n\":1,\"ab_group\":\"iap_hub:iap\",\"sdk_version\""));
            Assert.That(json, Does.Not.Contain(GroupStore));
        }
    }
}
