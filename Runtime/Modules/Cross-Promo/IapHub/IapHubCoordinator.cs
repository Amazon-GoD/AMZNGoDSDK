#if AMZN_CROSSPROMO_ENABLED && AMZN_IAP_ENABLED
using System;
using System.Collections.Generic;
using UnityEngine;
using static AMZNGoDSDK.Runtime.CrossPromoConfigurationManager;

namespace AMZNGoDSDK.Runtime
{
    /// <summary>
    /// Sells mini-games from cross-promo creatives and from the hub screen.
    ///
    /// A tap gets a click id, the click goes to the backend queue, and the purchase is handed
    /// to the In-App Purchase module together with where it came from. That module owns the
    /// attempt journal and the purchase events; this class turns its outcomes into what the
    /// game is told, closes the video the purchase was made from, and keeps the creatives of
    /// bought mini-games out of the pool. It also reports hub openings and the time spent in
    /// each mini-game.
    ///
    /// Lives on <see cref="CrossPromoModule"/>, which outlives any overlay.
    /// </summary>
    public sealed class IapHubCoordinator
    {
        public const string HubPlacement = "hub";

        private const string PlayKey = "AMZN_IapHubPlay";
        private const string GroupName = "iap_hub";
        private const int AwaitingParentDays = 3;

        private static IapHubArm s_arm = IapHubArm.None;

        private readonly CrossPromoModule _module;
        private InAppPurchaseModule _iap;

        private string _hubOpenId;
        private string _hubSource;

        private PlayState _play;
        private float _playResumedAt;

        /// <summary>The click made in the video that is on screen now; a purchase by it closes the video.</summary>
        private string _showClickId;

        private readonly Dictionary<string, Action<MiniGamePurchaseResult>> _callbacks =
            new Dictionary<string, Action<MiniGamePurchaseResult>>();

        private readonly List<Action<MiniGamePurchaseResult>> _purchasedListeners = new List<Action<MiniGamePurchaseResult>>();
        private readonly List<Action<MiniGamePurchaseResult>> _resultListeners = new List<Action<MiniGamePurchaseResult>>();
        private readonly List<Action> _ownedChangedListeners = new List<Action>();

        [Serializable]
        private sealed class PlayState
        {
            public string play_id;
            public string minigame_id;
            public string ab_group;
            public float seconds;
            public long last_pause_ts;
        }

        internal IapHubCoordinator(CrossPromoModule module)
        {
            _module = module;
        }

        #region Arm

        /// <summary>What creatives of mini-games do this session; chosen by the game.</summary>
        public static IapHubArm Arm => s_arm;

        /// <summary>The group every event of this session is tagged with; null until the game has chosen.</summary>
        public static string Group
        {
            get
            {
                switch (s_arm)
                {
                    case IapHubArm.Iap: return GroupName + ":iap";
                    case IapHubArm.Store: return GroupName + ":store";
                    default: return null;
                }
            }
        }

        /// <summary>Returns true when the arm changed.</summary>
        public static bool SetArm(IapHubArm arm)
        {
            if (s_arm == arm)
                return false;

            s_arm = arm;
            Debug.Log($"[IapHub] arm = {arm}, group = {Group ?? "none"}");
#if AMZN_ANALYTICS_ENABLED
            AnalyticsModule.SetAbGroup(Group);
#endif
            return true;
        }

        #endregion

        #region Catalog and ownership

        private InAppPurchaseModule Iap
        {
            get
            {
                if (_iap != null)
                    return _iap;

                _iap = SdkModuleRegistry.Get<InAppPurchaseModule>();

                if (_iap != null)
                {
                    _iap.AddPurchaseResultListener(OnPurchaseOutcome);
                    _iap.AddMiniGamesOwnedChangedListener(OnOwnedChanged);
                }

                return _iap;
            }
        }

        /// <summary>Subscribes to the purchase module if it is up; safe to call often.</summary>
        internal bool TryAttach() => Iap != null;

        internal void Detach()
        {
            if (_iap == null)
                return;

            _iap.RemovePurchaseResultListener(OnPurchaseOutcome);
            _iap.RemoveMiniGamesOwnedChangedListener(OnOwnedChanged);
            _iap = null;
        }

        /// <summary>
        /// Ownership is known: the purchase history was read at least once on this install.
        /// Before that nothing is sold, or a player who owns a game would be offered it again.
        /// </summary>
        public bool IsCatalogReady
        {
            get
            {
                var iap = Iap;
                return iap != null && iap.GetMiniGameProducts().Count > 0 && iap.HasReconciledOnThisInstall;
            }
        }

        internal bool HasReconciled => Iap != null && _iap.HasReconciledOnThisInstall;

        private bool TryFindBySku(string sku, out IapMiniGameProduct product)
        {
            product = default;
            var iap = Iap;

            if (iap == null || string.IsNullOrWhiteSpace(sku))
                return false;

            var products = iap.GetMiniGameProducts();

            for (int i = 0; i < products.Count; i++)
            {
                if (string.Equals(products[i].Sku, sku, StringComparison.Ordinal))
                {
                    product = products[i];
                    return true;
                }
            }

            return false;
        }

        private bool TryFindById(string miniGameId, out IapMiniGameProduct product)
        {
            product = default;
            var iap = Iap;

            if (iap == null || string.IsNullOrWhiteSpace(miniGameId))
                return false;

            var products = iap.GetMiniGameProducts();

            for (int i = 0; i < products.Count; i++)
            {
                if (string.Equals(products[i].MiniGameId, miniGameId, StringComparison.Ordinal))
                {
                    product = products[i];
                    return true;
                }
            }

            return false;
        }

        public IReadOnlyList<MiniGameInfo> GetMiniGames()
        {
            var iap = Iap;

            if (iap == null)
                return Array.Empty<MiniGameInfo>();

            var products = iap.GetMiniGameProducts();
            var result = new List<MiniGameInfo>(products.Count);

            for (int i = 0; i < products.Count; i++)
            {
                IapMiniGameProduct p = products[i];
                string price = null;

                try { price = iap.GetPriceDisplay(p.Sku); }
                catch (Exception e) { Debug.LogWarning($"[IapHub] price of '{p.Sku}' is unavailable: {e.Message}"); }

                result.Add(new MiniGameInfo(
                    p.MiniGameId, p.Sku, p.DisplayName, null, i,
                    iap.IsOwnedOrInGrace(p.Sku),
                    iap.HasEverPurchased(p.Sku),
                    p.Enabled,
                    iap.HasOpenPendingAttempt(p.Sku, AwaitingParentDays),
                    string.IsNullOrEmpty(price) ? null : price,
                    p.PriceUsd));
            }

            return result;
        }

        public bool IsOwned(string miniGameId) =>
            TryFindById(miniGameId, out var product) && _iap.IsOwnedOrInGrace(product.Sku);

        public IReadOnlyList<string> GetOwned()
        {
            var iap = Iap;
            var owned = new List<string>();

            if (iap == null)
                return owned;

            var products = iap.GetMiniGameProducts();

            for (int i = 0; i < products.Count; i++)
            {
                if (iap.IsOwnedOrInGrace(products[i].Sku))
                    owned.Add(products[i].MiniGameId);
            }

            return owned;
        }

        public bool HasEverPurchasedAny
        {
            get
            {
                var iap = Iap;

                if (iap == null)
                    return false;

                var products = iap.GetMiniGameProducts();

                for (int i = 0; i < products.Count; i++)
                {
                    if (iap.HasEverPurchased(products[i].Sku) || iap.IsOwnedOrInGrace(products[i].Sku))
                        return true;
                }

                return false;
            }
        }

        #endregion

        #region Creatives

        /// <summary>A tap on this creative buys a mini-game instead of opening the store.</summary>
        public bool IsIapCreative(PromoConfiguration config) =>
            s_arm == IapHubArm.Iap
            && config != null
            && TryFindBySku(config.IapSku, out var product)
            && product.Enabled;

        /// <summary>
        /// The creative must not be shown. In any arm: its mini-game is owned now, or — for a
        /// one-time purchase — was bought at least once, a refunded purchase included. A
        /// mini-game sold by subscription is offered again once the subscription has lapsed.
        /// In the Iap arm also while it cannot be sold: ownership is not known yet, the
        /// product is off sale, or a parent has been asked.
        /// </summary>
        public bool IsBlockedCreative(PromoConfiguration config)
        {
            if (config == null || !TryFindBySku(config.IapSku, out var product))
                return false;

            if (_iap.IsOwnedOrInGrace(product.Sku))
                return true;

            if (!product.IsSubscription && _iap.HasEverPurchased(product.Sku))
                return true;

            if (s_arm != IapHubArm.Iap)
                return false;

            return !_iap.HasReconciledOnThisInstall
                   || !product.Enabled
                   || _iap.HasOpenPendingAttempt(product.Sku, AwaitingParentDays);
        }

        /// <summary>"iap:&lt;mini-game id&gt;" for a creative that sells a mini-game, otherwise null.</summary>
        public string GetIapPaidAppId(PromoConfiguration config) =>
            IsIapCreative(config) && TryFindBySku(config.IapSku, out var product)
                ? PaidAppId(product.MiniGameId)
                : null;

        private static string PaidAppId(string miniGameId) => "iap:" + miniGameId;

        /// <summary>
        /// The extra fields of an impression or a click of this creative. Empty while the game
        /// has not chosen an arm and the creative sells nothing: such events stay as they were.
        /// </summary>
        public CrossPromoEventContext BuildCreativeContext(PromoConfiguration config)
        {
            bool iap = IsIapCreative(config);

            if (!iap && s_arm == IapHubArm.None)
                return default;

            return new CrossPromoEventContext
            {
                Mode = iap ? "iap" : "store",
                CreativeTitle = config?.Title,
                DonorMiniGame = _play?.minigame_id,
            };
        }

        /// <summary>
        /// A tap on a creative that sells a mini-game. Returns false when the creative is not
        /// one, so the caller falls back to the store. A tap while the purchase of the same
        /// product is still open is swallowed: no second click, no second dialog.
        /// </summary>
        public bool HandleCreativeClick(PromoConfiguration config, string placement)
        {
            if (!IsIapCreative(config) || !TryFindBySku(config.IapSku, out var product))
                return false;

            if (_iap.IsPurchaseInFlight(product.Sku))
            {
                Debug.Log($"[IapHub] tap ignored: purchase of '{product.Sku}' is in flight");
                return true;
            }

            var ctx = new IapPurchaseContext
            {
                ClickId = NewId(),
                MiniGameId = product.MiniGameId,
                Placement = placement,
                CreativeTitle = config.Title,
                DonorMiniGame = _play?.minigame_id,
                AbGroup = Group,
            };

            if (_module != null && _module.IsVideoPromoVisible && placement != CrossPromoModule.BannerPlacementName)
                _showClickId = ctx.ClickId;

            Debug.Log($"[IapHub] creative tap: title='{config.Title}', sku='{product.Sku}', placement={placement}, click_id={ctx.ClickId}");
            EnqueueClick(ctx);
            _iap.BuyProduct(product.Sku, ctx);
            return true;
        }

        /// <summary>The video closed: a late purchase answer must not close the next one.</summary>
        internal void OnVideoClosed() => _showClickId = null;

        #endregion

        #region Hub purchase

        /// <summary>
        /// The UNLOCK button of the hub. <paramref name="onResult"/> is called exactly once,
        /// whatever happens, so a spinner cannot hang.
        /// </summary>
        public void BuyMiniGame(string miniGameId, Action<MiniGamePurchaseResult> onResult)
        {
            var iap = Iap;
            IapMiniGameProduct product = default;
            bool known = iap != null && TryFindById(miniGameId, out product);

            var ctx = new IapPurchaseContext
            {
                ClickId = NewId(),
                MiniGameId = miniGameId,
                Placement = HubPlacement,
                HubSource = string.IsNullOrEmpty(_hubSource) ? "other" : _hubSource,
                HubOpenId = _hubOpenId,
                AbGroup = Group,
            };

            string blocked =
                iap == null ? "iap_disabled"
                : !known ? "unknown_minigame"
                : !IsCatalogReady ? "not_ready"
                : !product.Enabled ? "sales_disabled"
                : null;

            Debug.Log($"[IapHub] hub tap: minigame='{miniGameId}', click_id={ctx.ClickId}, blocked={blocked ?? "no"}");

            if (!string.IsNullOrWhiteSpace(miniGameId))
                EnqueueClick(ctx);

            if (blocked != null)
            {
                ReportBlocked(ctx, known ? product.Sku : null, known ? product.PriceUsd : 0f, blocked);
                var result = new MiniGamePurchaseResult(miniGameId, known ? product.Sku : null,
                    MiniGamePurchaseOutcome.Blocked, ctx.ClickId, null, HubPlacement, null, blocked);
                Invoke(onResult, result);
                Raise(_resultListeners, result);
                return;
            }

            if (onResult != null)
                _callbacks[ctx.ClickId] = onResult;

            iap.BuyProduct(product.Sku, ctx);
        }

        private void EnqueueClick(IapPurchaseContext ctx)
        {
#if AMZN_ANALYTICS_ENABLED
            try
            {
                var analytics = SdkModuleRegistry.Get<AnalyticsModule>();

                if (analytics == null)
                {
                    Debug.LogError("[IapHub] Analytics module is unavailable: cp_click is NOT sent.");
                    return;
                }

                bool hub = ctx.Placement == HubPlacement;
                analytics.EnqueueCrossPromoClick(PaidAppId(ctx.MiniGameId), ctx.Placement, new CrossPromoEventContext
                {
                    Mode = "iap",
                    ClickId = ctx.ClickId,
                    CreativeTitle = hub ? null : ctx.CreativeTitle,
                    DonorMiniGame = hub ? null : ctx.DonorMiniGame,
                    HubSource = hub ? ctx.HubSource : null,
                    HubOpenId = hub ? ctx.HubOpenId : null,
                });
            }
            catch (Exception e)
            {
                // A line of analytics must never break a purchase.
                Debug.LogError($"[IapHub] cp_click failed: {e}");
            }
#endif
        }

        private void ReportBlocked(IapPurchaseContext ctx, string sku, float priceUsd, string reason)
        {
#if AMZN_ANALYTICS_ENABLED
            try
            {
                SdkModuleRegistry.Get<AnalyticsModule>()?.TrackIapPurchaseResult(new IapPurchaseEventData
                {
                    ClickId = ctx.ClickId,
                    Sku = sku,
                    MiniGameId = ctx.MiniGameId,
                    Placement = ctx.Placement,
                    CreativeTitle = ctx.CreativeTitle,
                    DonorMiniGame = ctx.DonorMiniGame,
                    HubSource = ctx.HubSource,
                    HubOpenId = ctx.HubOpenId,
                    PriceUsdSdk = priceUsd,
                    AppstoreSdkMode = _iap != null ? _iap.AppstoreSdkMode : null,
                    AbGroup = ctx.AbGroup ?? string.Empty,
                    Result = "blocked",
                    Delivery = "live",
                    Reason = reason,
                    AttemptTsMs = NowMs(),
                });
            }
            catch (Exception e)
            {
                Debug.LogError($"[IapHub] cp_iap_purchase_result(blocked) failed: {e}");
            }
#endif
        }

        #endregion

        #region Outcomes

        private void OnPurchaseOutcome(IapPurchaseOutcome outcome)
        {
            if (outcome == null || !TryFindBySku(outcome.Sku, out var product))
                return;

            IapPurchaseContext ctx = outcome.Context;
            var result = new MiniGamePurchaseResult(product.MiniGameId, outcome.Sku, outcome.Result,
                ctx?.ClickId, outcome.ReceiptId, ctx?.Placement, ctx?.DonorMiniGame, outcome.Reason);

            bool purchased = outcome.Result == MiniGamePurchaseOutcome.SuccessNew
                             || outcome.Result == MiniGamePurchaseOutcome.AlreadyOwned
                             || outcome.Result == MiniGamePurchaseOutcome.ApprovedLater;

            Debug.Log($"[IapHub] outcome: minigame='{product.MiniGameId}', result={outcome.Result}, delivery={outcome.Delivery}, placement={ctx?.Placement ?? "none"}, click_id={ctx?.ClickId ?? "none"}");

            // The video the purchase was made from is native and lies above Unity: the hub
            // would open under it. A rewarded video closed this way still pays its reward.
            if (purchased && ctx?.ClickId != null && ctx.ClickId == _showClickId)
            {
                _showClickId = null;
                _module?.CompleteShowAfterPurchase();
            }

            // Bought, or waiting for a parent: its creatives leave the pool.
            if (purchased || outcome.Result == MiniGamePurchaseOutcome.Pending)
                _module?.RefreshPromoFilter();

            if (ctx?.ClickId != null && _callbacks.TryGetValue(ctx.ClickId, out var callback))
            {
                _callbacks.Remove(ctx.ClickId);
                Invoke(callback, result);
            }

            // Restored is a state, not an event: the game learns it from OwnedChanged.
            if (outcome.Result == MiniGamePurchaseOutcome.Restored)
                return;

            Raise(_resultListeners, result);

            if (purchased)
                Raise(_purchasedListeners, result);
        }

        private void OnOwnedChanged()
        {
            _module?.OnMiniGameOwnershipChanged();

            for (int i = _ownedChangedListeners.Count - 1; i >= 0; i--)
            {
                if (i >= _ownedChangedListeners.Count)
                    continue;

                try { _ownedChangedListeners[i]?.Invoke(); }
                catch (Exception e) { Debug.LogError($"[IapHub] OwnedChanged listener threw: {e}"); }
            }
        }

        public void AddPurchasedListener(Action<MiniGamePurchaseResult> listener) => Add(_purchasedListeners, listener);
        public void RemovePurchasedListener(Action<MiniGamePurchaseResult> listener) => _purchasedListeners.Remove(listener);
        public void AddResultListener(Action<MiniGamePurchaseResult> listener) => Add(_resultListeners, listener);
        public void RemoveResultListener(Action<MiniGamePurchaseResult> listener) => _resultListeners.Remove(listener);

        public void AddOwnedChangedListener(Action listener)
        {
            if (listener != null && !_ownedChangedListeners.Contains(listener))
                _ownedChangedListeners.Add(listener);
        }

        public void RemoveOwnedChangedListener(Action listener) => _ownedChangedListeners.Remove(listener);

        private static void Add(List<Action<MiniGamePurchaseResult>> list, Action<MiniGamePurchaseResult> listener)
        {
            if (listener != null && !list.Contains(listener))
                list.Add(listener);
        }

        private static void Raise(List<Action<MiniGamePurchaseResult>> list, MiniGamePurchaseResult result)
        {
            // A listener may remove itself while being called.
            var snapshot = list.ToArray();

            for (int i = 0; i < snapshot.Length; i++)
                Invoke(snapshot[i], result);
        }

        private static void Invoke(Action<MiniGamePurchaseResult> callback, MiniGamePurchaseResult result)
        {
            if (callback == null)
                return;

            try { callback(result); }
            catch (Exception e) { Debug.LogError($"[IapHub] purchase listener threw: {e}"); }
        }

        #endregion

        #region Hub and mini-game sessions

        public string CurrentMiniGame => _play?.minigame_id;

        public void TrackHubOpen(HubOpenSource source, string miniGameId, string clickId)
        {
            if (_play != null)
                EndPlay("hub");

            _hubOpenId = NewId();
            _hubSource = source == HubOpenSource.PostPurchase ? "post_purchase"
                : source == HubOpenSource.HomeIcon ? "home_icon"
                : "other";

            var iap = Iap;
            int catalog = iap != null ? iap.GetMiniGameProducts().Count : 0;
            int owned = GetOwned().Count;
            Debug.Log($"[IapHub] hub open: source={_hubSource}, hub_open_id={_hubOpenId}, owned={owned}/{catalog}");

#if AMZN_ANALYTICS_ENABLED
            try
            {
                SdkModuleRegistry.Get<AnalyticsModule>()?.TrackHubOpen(new HubOpenEventData
                {
                    HubOpenId = _hubOpenId,
                    HubSource = _hubSource,
                    MiniGameId = miniGameId,
                    ClickId = clickId,
                    OwnedCount = owned,
                    CatalogCount = catalog,
                });
            }
            catch (Exception e)
            {
                Debug.LogError($"[IapHub] cp_hub_open failed: {e}");
            }
#endif
        }

        public void EnterMiniGame(string miniGameId)
        {
            if (string.IsNullOrWhiteSpace(miniGameId))
            {
                Debug.LogError("[IapHub] EnterMiniGame: the id is empty.");
                return;
            }

            if (_play != null)
                EndPlay("enter_other");

            // The hub is behind: a tap on a creative inside the game is not a tap in the hub.
            _hubOpenId = null;
            _hubSource = null;

            _play = new PlayState
            {
                play_id = NewId(),
                minigame_id = miniGameId,
                ab_group = Group ?? string.Empty,
                seconds = 0f,
                last_pause_ts = NowMs(),
            };
            _playResumedAt = Time.realtimeSinceStartup;
            SavePlay();

            bool owned = IsOwned(miniGameId);
            Debug.Log($"[IapHub] enter: minigame='{miniGameId}', play_id={_play.play_id}, owned={owned}");

#if AMZN_ANALYTICS_ENABLED
            try
            {
                SdkModuleRegistry.Get<AnalyticsModule>()?.TrackMiniGameEnter(new MiniGamePlayEventData
                {
                    MiniGameId = miniGameId,
                    PlayId = _play.play_id,
                    Owned = owned,
                });
            }
            catch (Exception e)
            {
                Debug.LogError($"[IapHub] cp_minigame_enter failed: {e}");
            }
#endif
        }

        public void ExitMiniGame()
        {
            if (_play != null)
                EndPlay("exit");
        }

        private void EndPlay(string reason)
        {
            PlayState play = _play;
            _play = null;
            play.seconds += Mathf.Max(0f, Time.realtimeSinceStartup - _playResumedAt);
            PlayerPrefs.DeleteKey(PlayKey);
            PlayerPrefs.Save();

            Debug.Log($"[IapHub] exit: minigame='{play.minigame_id}', play_id={play.play_id}, reason={reason}, seconds={play.seconds:F0}");
            ReportExit(play, reason, 0L);
        }

        private static void ReportExit(PlayState play, string reason, long tsOverrideMs)
        {
#if AMZN_ANALYTICS_ENABLED
            try
            {
                SdkModuleRegistry.Get<AnalyticsModule>()?.TrackMiniGameExit(new MiniGamePlayEventData
                {
                    MiniGameId = play.minigame_id,
                    PlayId = play.play_id,
                    DurationSeconds = Mathf.Max(0, Mathf.RoundToInt(play.seconds)),
                    Reason = reason,
                    AbGroup = play.ab_group ?? string.Empty,
                    TsOverrideMs = tsOverrideMs,
                });
            }
            catch (Exception e)
            {
                Debug.LogError($"[IapHub] cp_minigame_exit failed: {e}");
            }
#endif
        }

        /// <summary>Time in a mini-game counts in the foreground only.</summary>
        internal void OnApplicationPause(bool paused)
        {
            if (_play == null)
                return;

            if (paused)
            {
                _play.seconds += Mathf.Max(0f, Time.realtimeSinceStartup - _playResumedAt);
                _play.last_pause_ts = NowMs();
                SavePlay();
            }

            _playResumedAt = Time.realtimeSinceStartup;
        }

        /// <summary>
        /// The app was killed inside a mini-game: its session is closed on the next launch,
        /// dated by the last moment the app was known to be in the foreground.
        /// </summary>
        internal void RecoverKilledSession()
        {
            if (_play != null || !PlayerPrefs.HasKey(PlayKey))
                return;

            string json = PlayerPrefs.GetString(PlayKey, string.Empty);
            PlayerPrefs.DeleteKey(PlayKey);
            PlayerPrefs.Save();

            PlayState play = null;

            try { play = JsonUtility.FromJson<PlayState>(json); }
            catch (Exception e) { Debug.LogWarning($"[IapHub] stored play session is unreadable: {e.Message}"); }

            if (play == null || string.IsNullOrEmpty(play.play_id) || string.IsNullOrEmpty(play.minigame_id))
                return;

            Debug.Log($"[IapHub] closing the play session the app was killed in: minigame='{play.minigame_id}', play_id={play.play_id}");
            ReportExit(play, "app_killed", play.last_pause_ts);
        }

        private void SavePlay()
        {
            PlayerPrefs.SetString(PlayKey, JsonUtility.ToJson(_play));
            PlayerPrefs.Save();
        }

        #endregion

        private static string NewId() => Guid.NewGuid().ToString();

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }
}
#endif
