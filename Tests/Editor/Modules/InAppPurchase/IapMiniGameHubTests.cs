using System;
using System.Collections.Generic;
using com.amazon.device.iap.cpt;
using NUnit.Framework;
using UnityEngine;

namespace AMZNGoDSDK.Runtime.Tests
{
    /// <summary>
    /// The no_response timer (90 s of foreground time, pauses do not count) and the mini-game catalog kept by
    /// IapProductCatalog (NonConsumable products with a MiniGameId, in settings order).
    /// </summary>
    public class IapMiniGameHubTests
    {
        // --- no_response timer ---

        private static List<string> Run(IapNoResponseTimer timer, ref float now, float seconds, float frame = 0.5f)
        {
            List<string> expired = null;
            float end = now + seconds;
            while (now < end - 0.0001f)
            {
                now += frame;
                var tick = timer.Tick(now);
                if (tick != null)
                    (expired ??= new List<string>()).AddRange(tick);
            }
            return expired;
        }

        [Test]
        public void NoResponseTimer_ExpiresAfterNinetySecondsOfForeground()
        {
            var timer = new IapNoResponseTimer();
            float now = 100f;
            timer.Start("click-1", "sku", now);

            Assert.IsNull(Run(timer, ref now, 89f));
            Assert.IsTrue(timer.IsInFlight("sku"));

            var expired = Run(timer, ref now, 1.5f);

            Assert.IsNotNull(expired);
            CollectionAssert.AreEqual(new[] { "click-1" }, expired);
            Assert.IsFalse(timer.IsInFlight("sku"));
            Assert.IsFalse(timer.HasEntries);
        }

        [Test]
        public void NoResponseTimer_PauseIsNotCounted()
        {
            var timer = new IapNoResponseTimer();
            float now = 0f;
            timer.Start("click-1", "sku", now);
            Assert.IsNull(Run(timer, ref now, 10f));

            // The store's dialog pauses the app for ten minutes.
            timer.SetPaused(true, now);
            now += 600f;
            Assert.IsNull(timer.Tick(now));
            timer.SetPaused(false, now);

            Assert.IsNull(Run(timer, ref now, 79f), "10 s before the pause + 79 s after it is still under the limit");
            Assert.IsNotNull(Run(timer, ref now, 1.5f));
        }

        [Test]
        public void NoResponseTimer_FocusLossIsNotCounted()
        {
            var timer = new IapNoResponseTimer();
            float now = 0f;
            timer.Start("click-1", "sku", now);

            timer.SetFocused(false, now);
            Assert.IsNull(Run(timer, ref now, 300f));
            timer.SetFocused(true, now);

            Assert.IsNull(Run(timer, ref now, 89f));
            Assert.IsNotNull(Run(timer, ref now, 1.5f));
        }

        [Test]
        public void NoResponseTimer_LongFrameWithoutPauseCallback_CountsAsOneCappedFrame()
        {
            var timer = new IapNoResponseTimer();
            float now = 0f;
            timer.Start("click-1", "sku", now);

            // The first frame after an unannounced pause brings its whole duration.
            now += 600f;
            Assert.IsNull(timer.Tick(now));

            Assert.IsNull(Run(timer, ref now, 88f));
            Assert.IsNotNull(Run(timer, ref now, 1.5f));
        }

        [Test]
        public void NoResponseTimer_IdleTimeBeforeThePurchase_IsNotCounted()
        {
            var timer = new IapNoResponseTimer();
            timer.Tick(0f);

            float now = 1000f;
            timer.Start("click-1", "sku", now);

            Assert.IsNull(Run(timer, ref now, 89f));
        }

        [Test]
        public void NoResponseTimer_Stop_RemovesTheAttempt()
        {
            var timer = new IapNoResponseTimer();
            float now = 0f;
            timer.Start("click-1", "sku-a", now);
            timer.Start("click-2", "sku-b", now);

            Assert.IsTrue(timer.Stop("click-1"));
            Assert.IsFalse(timer.Stop("click-1"));
            Assert.IsFalse(timer.IsInFlight("sku-a"));
            Assert.IsTrue(timer.IsInFlight("sku-b"));

            var expired = Run(timer, ref now, 91f);
            CollectionAssert.AreEqual(new[] { "click-2" }, expired);
        }

        // --- mini-game catalog ---

        private static NonConsumableProduct MiniGame(string sku, string miniGameId, string name = null,
            float priceUsd = 0f, bool enabled = true)
        {
            return new NonConsumableProduct
            {
                ProductId = sku,
                DisplayName = name,
                Enabled = enabled,
                MiniGameId = miniGameId,
                PriceUsd = priceUsd,
            };
        }

        [Test]
        public void Catalog_MiniGameProducts_AreNonConsumablesWithMiniGameId_InSettingsOrder()
        {
            var settings = new InAppPurchaseSettingData();
            settings.NonConsumableProducts.Add(MiniGame("mg_dino_merge", "mg_dino_merge", "Dino Merge", 1.99f));
            settings.NonConsumableProducts.Add(MiniGame("remove_ads", null, "Remove Ads"));
            settings.NonConsumableProducts.Add(MiniGame("mg_fight_hole_sku", " mg_fight_hole ", "Fight Hole", 2.99f, enabled: false));
            settings.NonConsumableProducts.Add(MiniGame("premium", "", "Premium"));

            var catalog = new IapProductCatalog();
            Assert.IsFalse(catalog.IsConfigured);
            catalog.Configure(settings);
            Assert.IsTrue(catalog.IsConfigured);

            var games = catalog.MiniGameProducts;
            Assert.AreEqual(2, games.Count);

            Assert.AreEqual("mg_dino_merge", games[0].MiniGameId);
            Assert.AreEqual("mg_dino_merge", games[0].Sku);
            Assert.AreEqual("Dino Merge", games[0].DisplayName);
            Assert.IsTrue(games[0].Enabled);
            Assert.AreEqual(1.99f, games[0].PriceUsd, 0.0001f);

            Assert.AreEqual("mg_fight_hole", games[1].MiniGameId);
            Assert.AreEqual("mg_fight_hole_sku", games[1].Sku);
            Assert.IsFalse(games[1].Enabled);
            Assert.AreEqual(2.99f, games[1].PriceUsd, 0.0001f);

            Assert.IsTrue(catalog.IsMiniGameSku("mg_dino_merge"));
            Assert.IsTrue(catalog.IsMiniGameSku("mg_fight_hole_sku"));
            Assert.IsFalse(catalog.IsMiniGameSku("remove_ads"));
            Assert.IsFalse(catalog.IsMiniGameSku("premium"));
            Assert.IsFalse(catalog.IsMiniGameSku("unknown"));
            Assert.IsFalse(catalog.IsMiniGameSku(null));

            Assert.AreEqual("mg_fight_hole", catalog.GetMiniGameId("mg_fight_hole_sku"));
            Assert.IsNull(catalog.GetMiniGameId("remove_ads"));

            Assert.IsTrue(catalog.TryResolve("mg_dino_merge", out var product));
            Assert.AreEqual(IapProductKind.NonConsumable, product.Kind);
            Assert.AreEqual("mg_dino_merge", product.MiniGameId);
            Assert.AreEqual(1.99f, product.PriceUsd, 0.0001f);

            // A mini-game is an ordinary long-lived purchasable product for everything else.
            Assert.IsTrue(catalog.LongLivedSkus.Contains("mg_dino_merge"));
            Assert.IsTrue(catalog.CanBuy("mg_dino_merge"));
            Assert.IsFalse(catalog.CanBuy("mg_fight_hole_sku"));
        }

        // --- the price string of a subscription comes from its term SKU ---

        private static IapProductCatalog CatalogWithTerm(string termSku, bool enabled = true)
        {
            var settings = new InAppPurchaseSettingData();
            settings.SubscriptionProducts.Add(new SubscriptionProduct
            {
                ProductId = "dino_sub", TermDays = 7, MiniGameId = "mg_dino_merge", TermSku = termSku, Enabled = enabled,
            });
            settings.SubscriptionProducts.Add(new SubscriptionProduct { ProductId = "vip_weekly", TermDays = 7 });

            var catalog = new IapProductCatalog();
            catalog.Configure(settings);
            return catalog;
        }

        private static void StorePrice(IapProductCatalog catalog, string sku, string price) =>
            catalog.StoreProductData(new Dictionary<string, ProductData>
            {
                { sku, new ProductData { Sku = sku, Price = price } },
            });

        [Test]
        public void Price_OfASubscription_IsThePriceOfItsTermSku()
        {
            var catalog = CatalogWithTerm(" dino_sub.weekly ");

            CollectionAssert.Contains(catalog.CatalogRequestSkus, "dino_sub.weekly", "the term SKU is asked for too");
            Assert.IsNull(catalog.GetPriceDisplay("dino_sub"), "no price until the store answers");

            StorePrice(catalog, "dino_sub.weekly", "$2.99");

            Assert.AreEqual("$2.99", catalog.GetPriceDisplay("dino_sub"));
        }

        [Test]
        public void Price_WithoutATermSkuOrItsPrice_IsThePriceOfTheProduct()
        {
            var noTerm = CatalogWithTerm(null);
            StorePrice(noTerm, "dino_sub", "$1.99");
            Assert.AreEqual("$1.99", noTerm.GetPriceDisplay("dino_sub"));
            Assert.AreEqual(2, noTerm.CatalogRequestSkus.Count);

            var termSilent = CatalogWithTerm("dino_sub.weekly");
            StorePrice(termSilent, "dino_sub", "$1.99");
            Assert.AreEqual("$1.99", termSilent.GetPriceDisplay("dino_sub"));
        }

        [Test]
        public void TermSku_ThatRepeatsAnotherProduct_IsIgnored()
        {
            var catalog = CatalogWithTerm("vip_weekly");
            StorePrice(catalog, "vip_weekly", "$9.99");

            Assert.IsNull(catalog.GetPriceDisplay("dino_sub"), "another product's price is not this one's");
            Assert.AreEqual("$9.99", catalog.GetPriceDisplay("vip_weekly"));
        }

        [Test]
        public void TermSku_OfADisabledSubscription_IsNotRequested()
        {
            var catalog = CatalogWithTerm("dino_sub.weekly", enabled: false);

            CollectionAssert.DoesNotContain(catalog.CatalogRequestSkus, "dino_sub.weekly");
        }

        [Test]
        public void Receipt_WithTheConfiguredTermSku_ResolvesToTheSubscription()
        {
            var catalog = CatalogWithTerm("weekly_dino_term");
            var receipt = new PurchaseReceipt { Sku = "weekly_dino_term", ProductType = "SUBSCRIPTION" };

            Assert.IsTrue(catalog.TryResolveReceipt(receipt, out var product));
            Assert.AreEqual("dino_sub", product.ProductId);
        }

        [Test]
        public void Catalog_SubscriptionWithMiniGameId_IsAMiniGameSoldBySubscription()
        {
            var settings = new InAppPurchaseSettingData();
            settings.SubscriptionProducts.Add(new SubscriptionProduct
            {
                ProductId = "dino_weekly", DisplayName = "Dino Merge", TermDays = 7,
                MiniGameId = " mg_dino_merge ", PriceUsd = 0.99f,
            });
            settings.SubscriptionProducts.Add(new SubscriptionProduct { ProductId = "vip_weekly", TermDays = 7 });
            settings.NonConsumableProducts.Add(MiniGame("robots_forever", "mg_robot_merge", "Robots", 1.99f));

            var catalog = new IapProductCatalog();
            catalog.Configure(settings);

            var games = catalog.MiniGameProducts;
            Assert.AreEqual(2, games.Count);

            Assert.AreEqual("mg_dino_merge", games[0].MiniGameId);
            Assert.AreEqual("dino_weekly", games[0].Sku);
            Assert.AreEqual("Dino Merge", games[0].DisplayName);
            Assert.AreEqual(0.99f, games[0].PriceUsd, 0.0001f);
            Assert.IsTrue(games[0].IsSubscription);

            Assert.AreEqual("mg_robot_merge", games[1].MiniGameId);
            Assert.IsFalse(games[1].IsSubscription);

            Assert.IsTrue(catalog.IsMiniGameSku("dino_weekly"));
            Assert.IsFalse(catalog.IsMiniGameSku("vip_weekly"), "a subscription without the id stays an ordinary one");
            Assert.AreEqual("mg_dino_merge", catalog.GetMiniGameId("dino_weekly"));

            Assert.IsTrue(catalog.TryResolve("dino_weekly", out var product));
            Assert.AreEqual(IapProductKind.Subscription, product.Kind);
            Assert.AreEqual(7, product.TermDays);
            Assert.IsTrue(catalog.LongLivedSkus.Contains("dino_weekly"));
            Assert.IsTrue(catalog.CanBuy("dino_weekly"));
        }

        [Test]
        public void Catalog_SameMiniGameIdOnASubscriptionAndAPurchase_SecondIsNotAMiniGame()
        {
            var settings = new InAppPurchaseSettingData();
            settings.SubscriptionProducts.Add(new SubscriptionProduct
            {
                ProductId = "dino_weekly", TermDays = 7, MiniGameId = "mg_dino_merge",
            });
            settings.NonConsumableProducts.Add(MiniGame("dino_forever", "mg_dino_merge"));

            var catalog = new IapProductCatalog();
            UnityEngine.TestTools.LogAssert.Expect(LogType.Warning,
                new System.Text.RegularExpressions.Regex("Duplicate MiniGameId"));
            catalog.Configure(settings);

            Assert.AreEqual(1, catalog.MiniGameProducts.Count);
            Assert.AreEqual("dino_weekly", catalog.MiniGameProducts[0].Sku);
            Assert.IsFalse(catalog.IsMiniGameSku("dino_forever"));
        }

        [Test]
        public void Settings_SubscriptionMiniGameFields_SurviveJsonRoundTrip()
        {
            var settings = new InAppPurchaseSettingData();
            settings.SubscriptionProducts.Add(new SubscriptionProduct
            {
                ProductId = "dino_weekly", TermDays = 7, MiniGameId = "mg_dino_merge", PriceUsd = 0.99f,
            });

            var loaded = JsonUtility.FromJson<InAppPurchaseSettingData>(JsonUtility.ToJson(settings));

            Assert.AreEqual("mg_dino_merge", loaded.SubscriptionProducts[0].MiniGameId);
            Assert.AreEqual(0.99f, loaded.SubscriptionProducts[0].PriceUsd, 0.0001f);

            // A config saved before the fields existed reads as an ordinary subscription.
            var old = JsonUtility.FromJson<InAppPurchaseSettingData>(
                "{\"SubscriptionProducts\":[{\"ProductId\":\"vip\",\"TermDays\":7,\"Enabled\":true}]}");
            Assert.IsTrue(string.IsNullOrEmpty(old.SubscriptionProducts[0].MiniGameId));
        }

        [Test]
        public void Catalog_Reconfigure_RebuildsMiniGameList()
        {
            var settings = new InAppPurchaseSettingData();
            settings.NonConsumableProducts.Add(MiniGame("mg_a", "mg_a"));
            var catalog = new IapProductCatalog();
            catalog.Configure(settings);
            catalog.Configure(settings);

            Assert.AreEqual(1, catalog.MiniGameProducts.Count);

            catalog.Configure(null);

            Assert.IsEmpty(catalog.MiniGameProducts);
            Assert.IsFalse(catalog.IsConfigured);
        }

        [Test]
        public void Catalog_DuplicateMiniGameId_SecondProductStaysAnOrdinaryProduct()
        {
            var settings = new InAppPurchaseSettingData();
            settings.NonConsumableProducts.Add(MiniGame("sku_a", "mg_same"));
            settings.NonConsumableProducts.Add(MiniGame("sku_b", "mg_same"));
            var catalog = new IapProductCatalog();

            catalog.Configure(settings);

            Assert.AreEqual(1, catalog.MiniGameProducts.Count);
            Assert.AreEqual("sku_a", catalog.MiniGameProducts[0].Sku);
            Assert.IsFalse(catalog.IsMiniGameSku("sku_b"));
            Assert.IsTrue(catalog.CanBuy("sku_b"));
        }

        [Test]
        public void Settings_SavedWithoutTheNewFields_LoadAsAnOrdinaryProduct()
        {
            const string oldJson =
                "{\"Enabled\":true,\"NonConsumableProducts\":[{\"ProductId\":\"remove_ads\",\"DisplayName\":\"Remove Ads\",\"Enabled\":true}]}";

            var settings = JsonUtility.FromJson<InAppPurchaseSettingData>(oldJson);
            var catalog = new IapProductCatalog();
            catalog.Configure(settings);

            Assert.AreEqual(1, settings.NonConsumableProducts.Count);
            Assert.IsTrue(string.IsNullOrEmpty(settings.NonConsumableProducts[0].MiniGameId));
            Assert.AreEqual(0f, settings.NonConsumableProducts[0].PriceUsd);
            Assert.IsEmpty(catalog.MiniGameProducts);
            Assert.IsTrue(catalog.CanBuy("remove_ads"));
        }

        [Test]
        public void Settings_MiniGameFields_SurviveJsonRoundTrip()
        {
            var settings = new InAppPurchaseSettingData();
            settings.NonConsumableProducts.Add(MiniGame("mg_dino_merge", "mg_dino_merge", "Dino Merge", 1.99f));

            var loaded = JsonUtility.FromJson<InAppPurchaseSettingData>(JsonUtility.ToJson(settings));

            Assert.AreEqual("mg_dino_merge", loaded.NonConsumableProducts[0].MiniGameId);
            Assert.AreEqual(1.99f, loaded.NonConsumableProducts[0].PriceUsd, 0.0001f);
        }
    }

    /// <summary>
    /// Ownership of a mini-game is the stored 'E' or 'G': a week without a reconciliation takes the legacy access
    /// away (grace) but not the mini-game; only a reconciliation snapshot closes it. IapEntitlementStore persists
    /// through PlayerPrefs, so the keys it writes are saved before and put back after every test.
    /// </summary>
    public class IapMiniGameOwnershipTests
    {
        private static readonly string[] Keys =
        {
            IapPrefsKeys.Entitlements,
            IapPrefsKeys.EverPurchasedSkus,
            IapPrefsKeys.LiveGrantProtection,
            IapPrefsKeys.EntitlementReconciledAt,
        };

        private const string Sku = "mg_dino_merge";

        private readonly Dictionary<string, string> _saved = new Dictionary<string, string>();

        [SetUp]
        public void SetUp()
        {
            _saved.Clear();
            foreach (var key in Keys)
            {
                if (PlayerPrefs.HasKey(key))
                    _saved[key] = PlayerPrefs.GetString(key, "");
                PlayerPrefs.DeleteKey(key);
            }
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var key in Keys)
            {
                if (_saved.TryGetValue(key, out var value))
                    PlayerPrefs.SetString(key, value);
                else
                    PlayerPrefs.DeleteKey(key);
            }
            PlayerPrefs.Save();
        }

        private static IapReconcileResult EmptySnapshot()
        {
            return new IapReconcileResult(new HashSet<string>(), new HashSet<string>(), new List<PurchaseReceipt>());
        }

        [Test]
        public void SubscriptionMiniGame_GraceTakesTheAccessAway()
        {
            // What a subscription mini-game's ownership reads: the effective access only.
            var store = new IapEntitlementStore();
            store.Load();
            store.ApplyLivePurchaseGrant(Sku, "receipt-1");
            Assert.IsTrue(store.GetEffectiveAccess(Sku));

            // Within the base grace plus one paid term nothing is taken.
            Assert.IsEmpty(store.EvaluateGrace(DateTime.UtcNow.AddDays(13), sku => 7));
            Assert.IsTrue(store.GetEffectiveAccess(Sku));

            // Past it the access is gone, although a one-time purchase would still be owned.
            CollectionAssert.AreEqual(new[] { Sku }, store.EvaluateGrace(DateTime.UtcNow.AddDays(15), sku => 7));
            Assert.IsFalse(store.GetEffectiveAccess(Sku));
            Assert.IsTrue(store.HasStoredAccessOrGrace(Sku));
        }

        [Test]
        public void HasStoredAccessOrGrace_UnknownSku_IsFalse()
        {
            var store = new IapEntitlementStore();
            store.Load();

            Assert.IsFalse(store.HasStoredAccessOrGrace(Sku));
            Assert.IsFalse(store.HasStoredAccessOrGrace(null));
            Assert.IsFalse(store.HasStoredAccessOrGrace(""));
        }

        [Test]
        public void EightDaysWithoutReconcile_MiniGameIsStillOwned()
        {
            var store = new IapEntitlementStore();
            store.Load();
            store.ApplyLivePurchaseGrant(Sku, "receipt-1");
            Assert.IsTrue(store.HasStoredAccessOrGrace(Sku));
            Assert.IsTrue(store.GetEffectiveAccess(Sku));

            // Eight days offline: the grace takes the legacy access away ('E' -> 'G').
            var revoked = store.EvaluateGrace(DateTime.UtcNow.AddDays(8), sku => 0);

            CollectionAssert.AreEqual(new[] { Sku }, revoked);
            Assert.IsFalse(store.GetEffectiveAccess(Sku), "the legacy check loses access after the grace");
            Assert.IsTrue(store.HasStoredAccessOrGrace(Sku), "the mini-game stays owned");

            // And after a restart.
            var restarted = new IapEntitlementStore();
            restarted.Load();
            Assert.IsFalse(restarted.GetEffectiveAccess(Sku));
            Assert.IsTrue(restarted.HasStoredAccessOrGrace(Sku));
        }

        [Test]
        public void ReconcileSnapshotWithoutTheReceipt_ClosesTheMiniGame()
        {
            var store = new IapEntitlementStore();
            store.Load();
            store.ApplyLivePurchaseGrant(Sku, "receipt-1");
            store.EvaluateGrace(DateTime.UtcNow.AddDays(8), sku => 0);

            // Well past the live-grant protection window: the snapshot is the truth.
            store.ApplySnapshot(EmptySnapshot(), new HashSet<string> { Sku }, DateTime.UtcNow.AddDays(9));

            Assert.IsFalse(store.HasStoredAccessOrGrace(Sku));
        }
    }
}
