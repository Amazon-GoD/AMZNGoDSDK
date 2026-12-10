using System;

namespace AMZNGoDSDK.Runtime
{
    // Mini-games sold as in-app products and the hub that lists them.
    //
    // The types live in Utlts, next to IapPublicTypes, on purpose: Cross-Promo, In-App Purchase,
    // Analytics and the core all use them, including the core's #else stubs that must compile
    // while a module's folder is switched off.

    /// <summary>
    /// What cross-promo creatives of mini-games do this session. None: the game has not chosen;
    /// such creatives behave as in Store. Store: they open the store page. Iap: they sell the
    /// mini-game in-app.
    /// </summary>
    public enum IapHubArm
    {
        None = 0,
        Store = 1,
        Iap = 2,
    }

    /// <summary>Where the hub screen was opened from.</summary>
    public enum HubOpenSource
    {
        PostPurchase = 0,
        HomeIcon = 1,
        Other = 2,
    }

    /// <summary>
    /// The outcome of one purchase attempt of a mini-game. Restored never reaches the game's
    /// listeners: it is a state, not an event (see MiniGamesOwnedChanged).
    /// </summary>
    public enum MiniGamePurchaseOutcome
    {
        SuccessNew = 0,
        AlreadyOwned = 1,
        Pending = 2,
        ApprovedLater = 3,
        Restored = 4,
        FailedOrCancelled = 5,
        InvalidSku = 6,
        NotSupported = 7,
        Blocked = 8,
        Error = 9,
        NoResponse = 10,
    }

    /// <summary>One mini-game of the hub, as the game should draw it.</summary>
    public readonly struct MiniGameInfo
    {
        public readonly string Id;
        public readonly string Sku;
        public readonly string Title;
        public readonly string IconUrl;
        public readonly int Order;

        /// <summary>The right to play is held: a stored entitlement, or its offline grace.</summary>
        public readonly bool Owned;

        /// <summary>Bought at least once, a refunded purchase included.</summary>
        public readonly bool EverPurchased;

        public readonly bool ForSale;

        /// <summary>A purchase is waiting for a parent's approval (asked within the last 3 days).</summary>
        public readonly bool AwaitingParent;

        /// <summary>The price as the store returned it, in the player's currency; null until it has.</summary>
        public readonly string PriceDisplay;

        /// <summary>The base price from the build settings; 0 when not set.</summary>
        public readonly float PriceUsdSdk;

        public MiniGameInfo(string id, string sku, string title, string iconUrl, int order, bool owned,
            bool everPurchased, bool forSale, bool awaitingParent, string priceDisplay, float priceUsdSdk)
        {
            Id = id;
            Sku = sku;
            Title = title;
            IconUrl = iconUrl;
            Order = order;
            Owned = owned;
            EverPurchased = everPurchased;
            ForSale = forSale;
            AwaitingParent = awaitingParent;
            PriceDisplay = priceDisplay;
            PriceUsdSdk = priceUsdSdk;
        }
    }

    /// <summary>What the game is told about a purchase attempt of a mini-game.</summary>
    public readonly struct MiniGamePurchaseResult
    {
        public readonly string MiniGameId;
        public readonly string Sku;
        public readonly MiniGamePurchaseOutcome Outcome;
        public readonly string ClickId;

        /// <summary>Null when the outcome carries no receipt.</summary>
        public readonly string ReceiptId;

        /// <summary>interstitial / rewarded / banner / hub.</summary>
        public readonly string Placement;

        /// <summary>The mini-game the player was in when tapping a creative; null in the host game and for the hub.</summary>
        public readonly string DonorMiniGame;

        /// <summary>For Blocked and Error.</summary>
        public readonly string Reason;

        public MiniGamePurchaseResult(string miniGameId, string sku, MiniGamePurchaseOutcome outcome,
            string clickId, string receiptId, string placement, string donorMiniGame, string reason)
        {
            MiniGameId = miniGameId;
            Sku = sku;
            Outcome = outcome;
            ClickId = clickId;
            ReceiptId = receiptId;
            Placement = placement;
            DonorMiniGame = donorMiniGame;
            Reason = reason;
        }
    }

    /// <summary>
    /// Where a purchase of a mini-game came from. Handed to InAppPurchaseModule.BuyProduct(sku, ctx)
    /// and kept in the attempt journal, so the source survives the app being killed on the
    /// store's dialog.
    /// </summary>
    [Serializable]
    public sealed class IapPurchaseContext
    {
        public string ClickId;
        public string MiniGameId;
        public string Placement;
        public string CreativeTitle;
        public string DonorMiniGame;
        public string HubSource;
        public string HubOpenId;
        public string AbGroup;
    }

    /// <summary>The outcome of a purchase as the In-App Purchase module reports it to the hub coordinator.</summary>
    public sealed class IapPurchaseOutcome
    {
        public string Sku;
        public MiniGamePurchaseOutcome Result;

        /// <summary>The store's raw status, or null.</summary>
        public string AmazonStatus;

        /// <summary>For Blocked and Error.</summary>
        public string Reason;

        public string ReceiptId;

        /// <summary>"live" (the answer to a purchase) or "reconcile" (a receipt found in the purchase history).</summary>
        public string Delivery;

        /// <summary>The state of the journal record the receipt was matched with; may be null.</summary>
        public string MatchedState;

        /// <summary>From the journal; null for Restored and for a receipt without a record.</summary>
        public IapPurchaseContext Context;
    }

    /// <summary>
    /// A mini-game product from the build settings: a subscription or a one-time purchase
    /// with a MiniGameId.
    /// </summary>
    public readonly struct IapMiniGameProduct
    {
        public readonly string MiniGameId;
        public readonly string Sku;
        public readonly string DisplayName;
        public readonly bool Enabled;
        public readonly float PriceUsd;

        /// <summary>
        /// Sold as a subscription: the game is open while the subscription is paid for and is
        /// taken back when a term ends without renewal, after which it can be sold again.
        /// </summary>
        public readonly bool IsSubscription;

        public IapMiniGameProduct(string miniGameId, string sku, string displayName, bool enabled, float priceUsd,
            bool isSubscription = false)
        {
            MiniGameId = miniGameId;
            Sku = sku;
            DisplayName = displayName;
            Enabled = enabled;
            PriceUsd = priceUsd;
            IsSubscription = isSubscription;
        }
    }

    /// <summary>
    /// Extra fields of cp_impression / cp_click for creatives that sell a mini-game and for
    /// taps in the hub. An event without a context is built exactly as before.
    /// </summary>
    public struct CrossPromoEventContext
    {
        /// <summary>"iap" or "store"; empty means "no context".</summary>
        public string Mode;

        /// <summary>Clicks in "iap" mode only.</summary>
        public string ClickId;

        public string CreativeTitle;
        public string DonorMiniGame;
        public string HubSource;
        public string HubOpenId;

        public bool HasValue => !string.IsNullOrEmpty(Mode);
    }

    /// <summary>
    /// The fields of cp_iap_purchase_start and cp_iap_purchase_result. One carrier for both:
    /// a result repeats the source of its attempt, taken from the journal.
    /// </summary>
    public sealed class IapPurchaseEventData
    {
        public string ClickId;
        public string Sku;
        public string MiniGameId;
        public string Placement;
        public string CreativeTitle;
        public string DonorMiniGame;
        public string HubSource;
        public string HubOpenId;
        public string PriceDisplay;

        /// <summary>0 = not set, the field is left out.</summary>
        public float PriceUsdSdk;

        public string RequestId;

        /// <summary>SANDBOX / PRODUCTION / unknown.</summary>
        public string AppstoreSdkMode;

        /// <summary>
        /// The group at the moment of the tap, from the journal. Null means "the current one";
        /// an empty string means "none".
        /// </summary>
        public string AbGroup;

        // --- result only ---

        /// <summary>success_new / already_owned / pending / approved_later / restored / failed_or_cancelled /
        /// invalid_sku / not_supported / blocked / error / no_response.</summary>
        public string Result;

        /// <summary>live / reconcile.</summary>
        public string Delivery;

        public string MatchedState;
        public string ReceiptId;

        /// <summary>The store's purchase time in milliseconds; 0 = none.</summary>
        public long PurchaseDateMs;

        public string AmazonStatus;
        public string Reason;

        /// <summary>Only for success_new and approved_later with a receipt.</summary>
        public string AmazonUserId;

        /// <summary>When the attempt started, device clock, milliseconds; 0 = none.</summary>
        public long AttemptTsMs;
    }

    /// <summary>The fields of cp_hub_open.</summary>
    public sealed class HubOpenEventData
    {
        public string HubOpenId;

        /// <summary>post_purchase / home_icon / other.</summary>
        public string HubSource;

        public string MiniGameId;
        public string ClickId;
        public int OwnedCount;
        public int CatalogCount;
    }

    /// <summary>The fields of cp_minigame_enter and cp_minigame_exit.</summary>
    public sealed class MiniGamePlayEventData
    {
        public string MiniGameId;
        public string PlayId;

        /// <summary>Enter only.</summary>
        public bool Owned;

        /// <summary>Exit only: seconds in the foreground.</summary>
        public int DurationSeconds;

        /// <summary>Exit only: exit / enter_other / hub / app_killed.</summary>
        public string Reason;

        /// <summary>Null means "the current group"; an empty string means "none".</summary>
        public string AbGroup;

        /// <summary>Exit after the app was killed: the time of the last pause. 0 = now.</summary>
        public long TsOverrideMs;
    }
}
