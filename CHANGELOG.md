# Changelog

All notable changes to the AMZN GoD SDK package are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

Needs backend support for the new events and fields before it is released.
Games without mini-games need no changes: with no `MiniGameId` in the IAP
settings and no arm chosen, every payload is built as in 1.0.15.
Without the new Remote Config parameter ads and subscriptions work as in 1.0.15.

### Added

- **Remote switch for ads and subscriptions.** The Firebase Remote Config
  parameter `monetization_enable` set to `false` turns off interstitial and
  rewarded ads, the cross-promo and AppLovin MAX banners, `ShowSubBanner` and
  new subscription purchases, starting from the next launch. MAX is not
  initialized while ads are off. Active subscriptions, one-time and consumable
  purchases are not affected. The parameter name is set in SDK Settings →
  Firebase → Monetization Remote Config Key. See
  `Runtime/Modules/Firebase/MonetizationRemoteConfig.md`.
- While ads are off, `ShowRewarded` shows nothing and grants the reward at once
  (`onRewarded`, then `onClose`). The same applies on the first launch until
  Remote Config answers.
- `AmznGoDSDKCore.IsMonetizationEnabled` / `OnMonetizationChanged`: hide the
  game's own subscription buttons.
- **Mini-games sold as in-app products, and the games hub.** A cross-promo
  creative with an `IapSku` (a field of an ordinary `Videos` entry) can sell a
  mini-game built into the same app instead of opening the store. See "Мини-игры
  за IAP и хаб игр" in the Cross-Promo README.
  - Catalog in the build: `NonConsumableProducts` entries got `MiniGameId` and
    `PriceUsd` (SDK Settings → In-App Purchase).
  - The game chooses what such creatives do with `SetIapHubArm(Iap | Store)`;
    the session's events are tagged `ab_group: iap_hub:iap|store`.
  - New API on `AmznGoDSDKCore`: `GetMiniGames`, `IsMiniGameOwned`,
    `GetOwnedMiniGames`, `HasEverPurchasedMiniGame`, `IsIapHubCatalogReady`,
    `BuyMiniGame`, `TrackHubOpen`, `EnterMiniGame` / `ExitMiniGame`,
    `CurrentMiniGame`, and the `MiniGamePurchased`, `MiniGamePurchaseResult`,
    `MiniGamesOwnedChanged` listeners. Types are in `IapHubPublicTypes.cs`.
  - A purchase made from a video closes the video; a rewarded video that has
    not played to the end still pays its reward, once.
  - Creatives of a mini-game that was bought at least once are never shown
    again, in any arm. In the Iap arm they are also held back until the purchase
    history has been read on this install, while the product is off sale, and
    while a parent's approval is awaited.
- **Purchase attempt journal** (`AMZN_IapHubAttempts`): every tap that starts a
  purchase of a mini-game gets a `click_id` that survives the app being killed
  on the store's dialog, and is matched with the store's answer or with a
  receipt found later in the purchase history. `PENDING` (Amazon Kids) and a
  missing answer (`no_response` after 90 s in the foreground) are outcomes of
  their own. `ALREADY_ENTITLED` is now treated like `ALREADY_PURCHASED`.
- **Backend events:** `cp_iap_purchase_start`, `cp_iap_purchase_result`,
  `cp_hub_open`, `cp_minigame_enter`, `cp_minigame_exit`; `cp_impression` and
  `cp_click` got `mode`, `click_id`, `creative_title`, `donor_minigame`,
  `hub_source`, `hub_open_id`; every event carries `ab_group` once a group is
  set. A mini-game is reported as `paid_app_id: "iap:<MiniGameId>"`.
- **Critical events** (`cp_iap_purchase_start`, `cp_iap_purchase_result`,
  `cp_click` with `mode: iap`) are queued synchronously, are not evicted by
  ordinary events, are not dropped on a wrong device clock (`clock_bad`), and
  are retried every 60 s while any is queued.
- **Debug purchases** for the editor and development builds:
  `SetMiniGameDebugPurchaseDialog` answers a mini-game purchase with the game's
  own dialog; `DebugResetMiniGamePurchases` forgets them.

### Changed

- With Remote Config enabled the SDK fetches it on every launch. Before, games
  without Adjust fetched at most once per **Fetch interval** (12 hours).
- On the first launch after an install, ads and subscription banners wait for
  the first Remote Config answer, at most the fetch timeout plus 5 seconds.
- The rotation of subscription banners continues between launches. Before, it
  restarted with every launch, so a game showing one banner per launch always
  showed the first one.
- The cross-promo / MAX banner is hidden while a subscription banner is open:
  the native MAX banner was drawn on top of it, and a covered cross-promo banner
  kept counting impressions.
- "The cross-promo config arrived" is now decided before creatives are filtered
  out as installed or bought, so a pool emptied by the filter no longer makes
  the SDK refetch the config in a loop.

### Fixed

- A subscription without banner images no longer takes a turn in the
  `ShowSubBanner` rotation. SDK Settings stores an empty `default` placement for
  every subscription, so on its turn the call logged an error and showed
  nothing. Placements without images are skipped as well.
- The rotation moves only when a banner was actually shown.
- Rotating the device with a subscription banner open no longer restarts the
  close-button delay.

### Not in this version

Compared with the task for 1.1.0: no `iap_share` bucket experiment or QA
devices (the game switches the arm itself), no `iap_videos` / `minigame_id`
(the `IapSku` of an ordinary creative is used), no `iap_minigames` overrides,
`iap_sales_enabled` or `paid_package`, and no new `SimulatedAmazonStore` modes.

## [1.0.15] - 2026-12-16

Games need no code changes. The backend has to store the two new fields before
they are of any use; a backend that does not know them ignores them.

### Added

- **Child profiles are told apart in analytics.** An Amazon Kids child profile
  has no Fire ID (Fire OS reports the advertising ID as all zeros), so its
  events went out as `device_id_hash: "unattributed"`, the same as every other
  device without a Fire ID. Events built in a session without a Fire ID now
  carry `install_id` (32 hex, random, per installation, kept in PlayerPrefs)
  and, when the system reported the all-zero ID, `child_profile: true`, both
  right before `sdk_version`. `device_id_hash` stays `unattributed`. Events
  from a device with a Fire ID do not change. `first_open` is not sent again,
  and `iap_link` / `attribution` are still not sent without a Fire ID. See
  "Analytics persistence and identity" in the README.

### Changed

- An advertising ID made of zeros and dashes only is treated as the all-zero
  ID whatever its length. Before, only the exact 36-character value was: a
  shorter all-zero value (Amazon's documentation prints the child-profile ID
  with 11 zeros in the last group) would have been hashed as a device ID shared
  by every such profile.

## [1.0.14] - 2026-11-24

No backend changes. Games need no code changes; existing configs behave as in
1.0.13.

### Added

- **`10s_cross` in the creative JSON.** A root field next to `Videos`:
  `"10s_cross": "yes"` shows the close button of the cross-promo video at the
  10th second of playback (interstitial and rewarded); `"no"` or no field keeps
  it at the end of the video. A video shorter than 10 seconds keeps the button
  at its end. Closing a rewarded video before the end gives no reward. The
  field is read from the creative JSON only, not from the master JSON.
- **SDK Settings → AppLovin MAX → Banner Sources.** Two checkboxes,
  `Cross-Promo Banner` and `AppLovin Banner` (the former `Banner Fallback`).
  With `Cross-Promo Banner` off the MAX banner is shown from the start, without
  waiting for the cross-promo caps. Old configs keep both sources on.

### Changed

- **Amazon IAP no longer ships native code.** The 32-bit-only
  `libAmazonIapV2Bridge.so` (armeabi-v7a, armeabi, x86) is replaced by
  `AmznGoDIapBridge.java`: the same plugin controller and JSON protocol,
  responses still arrive through `UnitySendMessage`. The module now builds for
  any ABI, including ARM64. With the module enabled the SDK adds the R8/ProGuard
  keep rules for the bridge to the generated Gradle project itself. An ARM64
  build still needs IL2CPP and a Force Resolve in the Android Resolver after the
  architectures change.

### Fixed

- Unity VideoPlayer fallback path: a rewarded cross-promo video closed before
  its end no longer leaves a pending reward that the next completed video would
  grant.

## [1.0.13] - 2026-11-11

No backend changes. Existing integrations behave as in 1.0.12.

### Added

- `AmznGoDSDKCore.SetBannerProviderEnabled(BannerProvider, bool)` /
  `IsBannerProviderEnabled(BannerProvider)`: switch one banner provider off and
  keep the other. `CrossPromo` off leaves the slot to the AppLovin MAX banner
  alone (shown without waiting for the cross-promo caps; empty when MAX cannot
  serve). `AppLovin` off is the existing
  `SetAppLovinBannerFallbackEnabled(false)`. Independent of the slot master
  switch `SetCrossPromoBannerEnabled`.

## [1.0.12] - 2026-11-11

No backend changes. Games need no code changes to get the banner fix.

### Added

- **Banner controls on `AmznGoDSDKCore`.** The cross-promo banner slot can now
  be driven from the SDK facade; the state lives on the SDK object and survives
  scene changes:
  - `SetCrossPromoBannerEnabled(bool)` / `IsCrossPromoBannerEnabled`: master
    switch for the cross-promo creative and the AppLovin MAX banner together;
  - `SetAppLovinBannerFallbackEnabled(bool)` /
    `IsAppLovinBannerFallbackEnabled`: allow or forbid replacing the
    cross-promo banner with MAX after the caps are exhausted;
  - `SetAppLovinBannerPosition(AppLovinBannerPosition)` /
    `AppLovinBannerPosition`: screen anchor of the MAX banner (`BottomCenter`,
    `TopCenter`, `BottomLeft`, `BottomRight`, `TopLeft`, `TopRight`);
  - `CurrentBannerProvider` / `OnBannerProviderChanged`: `None`, `CrossPromo`
    or `AppLovin`.
- SDK Settings → AppLovin: **Banner Position** and **Banner Fallback** set the
  defaults. Configs without the new fields keep `BottomCenter` with the
  fallback on.
- SDK Settings → In-App Purchase: **Sub Banner Close Delay (s)** sets how long
  after `ShowSubBanner` the close button appears (`0` = immediately). One value
  for every subscription and placement. It replaces the `_closeButtonDelay`
  value on the banner prefab, which the SDK no longer reads; configs without
  the field keep 4 seconds.

### Fixed

- The cross-promo banner was not hidden when the AppLovin MAX banner took the
  slot: the frozen creative stayed on screen next to (or under) the MAX banner.
  The controller added a second `CanvasGroup` for its own switching, Unity
  allows only one per GameObject, so the reference was null and hiding did
  nothing. The controller now shares the banner's single `CanvasGroup` with the
  game and restores the game's values when the creative returns.
- The banner slot is no longer left empty while MAX loads its first banner or
  has no fill: the cross-promo creative stays until MAX has an ad to draw.

## [1.0.11] - 2026-11-05

Deploy the backend first (see Upgrade notes).

### Added

- **Game profile in first_open.** `free_first_open` / `paid_first_open` carry
  up to seven new top-level fields right after the 1.0.10 claim fields, before
  `sdk_version`: the keys the build itself holds, so BI can compare them with
  the game's card on the **Игры** page («Ключи сборки»):
  - `firebase_project_id`, `firebase_app_id`: the `project_id` and
    `google_app_id` string resources that Firebase generates from
    `google-services.json`; only when the Firebase module is enabled;
  - `appmetrica_key_fp`: the first 12 hex characters of SHA-256 of the
    AppMetrica key from SDK Settings (trimmed, lowercase); only when AppMetrica
    is enabled and the key is a UUID. The key itself is never sent;
  - `applovin_google_app_id`: the AdMob App ID from the APK manifest
    (`com.google.android.gms.ads.APPLICATION_ID`; MAX writes it only when its
    Google adapter is installed), and `applovin_inter_unit`,
    `applovin_reward_unit`, `applovin_banner_unit` from SDK Settings; only when
    AppLovin is enabled.

  Each value is checked with the backend's rule and left out when it does not
  match. The profile is read from the build's static data (resources, manifest,
  SDK Settings) once per process, and only when first_open is actually sent;
  FirebaseApp, MaxSdk and AppMetrica are not called and there are no new
  settings. If the read fails, first_open goes without the profile. Other
  events do not change. The first_open log line lists the names of the profile
  fields (`profile=...`), never their values.

### Changed

- The repository is public. `.gitignore` and the release-tree check
  (`SdkReleaseTreeVerifier`) now refuse `google-services.json`,
  `google-services.xml`, `amzn_god_sdk.json` and `AppLovinSettings.asset`.

### Upgrade notes

- **Deploy the backend first**: an older backend drops the profile fields, and
  first_open is never resent for those installs.
- Installs that update from an older version do not send first_open again, so
  each build reports its profile only from its new installs.
- Before a game ships 1.0.11, enter its keys in its card on **Игры** («Ключи
  сборки»); otherwise the comparison shows «в админке пусто».
- Wire example: `Documentation~/README.md`, section "Console ID and first_open
  fields".

## [1.0.10] - 2026-11-02

Includes all 1.0.9 changes below: 1.0.9 shipped only as `1.0.9-beta.1`.
Deploy the backend first (see Upgrade notes of 1.0.10 and 1.0.9).

### Added

- **Console ID.** `AMZN GoD > SDK Settings > Analytics > Console ID` takes the
  game's ID from the BI admin (the **Игры** page: issued with the game on
  **+ Добавить игру**, or in an existing game's card), for example `F000042-0`: `F`
  (free) or `P` (paid) listing, a 6-digit game number, and the copy number
  after the dash (`0` is the original). The same ID starts the App title in the
  Amazon console, so BI can map a new game's bundle, Adjust token and ASIN by
  itself. The field validates the format as you type. Changing the ID records
  the Android bundle (Package Name, even when another platform is active) in
  `Analytics.ConsoleIdBundle` and shows «ID введён для <bundle>». Games without an ID keep working as before.
- `free_first_open` / `paid_first_open` carry four new top-level fields right
  before `sdk_version`: `console_id` (only when the ID is valid),
  `adjust_app_token` (only when the Adjust module is enabled and its key is a
  12-character `[a-z0-9]` app token), `is_debug` (`Debug.isDebugBuild`, always
  sent) and `installer` (`Application.installerName`, only when it matches
  `^[0-9A-Za-z._+:-]{1,64}$`). Other events, the once-per-install flag and the
  retry logic are unchanged.
- `AdjustSettingData.AllowSandboxInRelease` (default off) and the matching
  **Allow Sandbox in release** toggle, shown when Environment is Sandbox.
- Build checks (`ConsoleIdBuildGuard`, also run by **Сохранить и собрать APK**):
  - with Analytics enabled and a Console ID set, the build stops when the ID is
    malformed, when it was entered for another bundle («Console ID вводили для
    X, а собираете Y. Это копия шаблона? Выдайте новый ID»), or when its letter
    does not match App Type (`F` = Free, `P` = Paid); an empty Console ID is
    only a warning;
  - with Adjust enabled, the build stops when the key is not a 12-character
    `[a-z0-9]` app token, and when a non-development build uses the Sandbox
    environment without **Allow Sandbox in release**.
- EditMode tests (`Tests/Editor`): the ID format, the first_open fields and the
  build checks, plus settings conversion, dependency handling and the
  Analytics, Cross-Promo, Firebase and IAP modules (one test assembly per
  module). They compile only in a project that lists `com.amzngod.amzngodsdk`
  in `testables`, and `.unitypackage` exports leave them out, so games are not
  affected. In the SDK project a failing test stops any Player build and SDK
  export or release.

### Upgrade notes

- **Deploy the backend first.** The backend keeps only allowlisted top-level
  fields: it must accept `console_id`, `adjust_app_token`, `is_debug` and
  `installer` before any game ships this version. An older backend drops them
  silently, and `first_open` is sent once per install, so those installs never
  report them.
- Existing games need no changes for the Console ID: an empty ID is a warning.
  An existing game that moves to this version can get an ID in its card on
  **Игры** («Выдать Console ID»).
  The Adjust checks apply to every game with Adjust enabled: any build with
  an invalid key, and a release build with Sandbox, now stops. Switch to
  Production, or turn on **Allow Sandbox in release** for a test build.
- Wire example: `Documentation~/README.md`, section "Console ID and first_open
  fields".

## [1.0.9] - not released as stable (beta `1.0.9-beta.1`, included in 1.0.10)

### Changed

- Batch backend banner impressions. Counted Cross-Promo banner impressions are
  sent per `paid_app_id` as one `cp_impression` with `placement: "banner"` and
  `"n": <count>`. MAX banner revenue callbacks are sent per network, ad unit and
  revenue precision as one `mediation_impression` with `placement: "banner"`,
  `n`, and `revenue` = the sum in USD for those `n` impressions. Impressions
  with unknown revenue (MAX `-1`) form a separate batch sent with
  `"revenue": -1`. A batch closes 5 minutes after its first impression; earlier
  only at 1000 impressions, at the UTC day boundary, when the device clock moves
  back, and on quit. Focus loss and pause do not close open batches (a pause
  only queues batches whose 5 minutes are already up), because they happen on
  every full-screen ad and purchase. With the usual 7-10 creatives in rotation
  the Cross-Promo banner sends about 1.2-1.8 requests per minute instead of 7.5
  (about K/5 for K creatives), plus about 0.2 per minute per MAX banner ad unit
  instead of one per refresh. The window
  closes a batch only while the device is online and no earlier banner event is
  still undelivered; otherwise impressions keep accumulating in the same batch.
  An undelivered banner event (transient failure: network, 5xx, 401/403/408/429)
  is retried once a minute during the session, so a single failure no longer
  stalls the window until the next pause, focus change or launch.
  Its `ts` is the first impression's time and each batch has its own
  `event_id`. The banner visibility rules are unchanged. Interstitial and
  rewarded impressions and all clicks are still sent one event each.
- Open batches are persisted in PlayerPrefs (`amzn_banner_impression_batches`)
  after every impression and survive pause, process kill and crash. A batch is
  moved into the event queue only when one of the 10 banner slots is free
  (oldest batch first), so queuing a batch never evicts another one; the rest
  wait in the store. The store holds at most 64 batches; past that the oldest
  is dropped with a warning (only reachable after days without delivery).
- MAX banner `mediation_impression` events share the 10-slot low-priority queue
  budget with Cross-Promo banner impressions, so they can no longer evict
  clicks, first opens or IAP links. As before, queued banner events still yield
  to regular events once 50 regular events fill the queue.
- `AmznGoDSDKCore.SdkVersion` reports the package version instead of the stale
  `0.5.0`. Its single source is `SdkPackageVersion.Value`
  (`Runtime/Utlts/SdkPackageVersion.cs`). The release pipeline stamps it together
  with `package.json`, and the release-tree verifier rejects a mismatch.

### Added

- Subscription banner: `AmznGoDSDKCore.Instance.ShowSubBanner(sku = null, placement = null,
  onClosed = null)`, `ShowSubBanner(params (string sku, string placement)[] banners)` (with
  an optional `onClosed` first), `HideSubBanner()` and `IsSubBannerVisible`. A full-screen
  offer with a background per placement, a gently pulsing buy button that purchases the
  shown SKU and a close button that appears after 4 seconds. Without a SKU the enabled
  subscriptions are shown in rotation; with a set of (SKU, placement) pairs those pairs
  rotate. Without a placement each subscription rotates its own placements. Active
  subscriptions are skipped. The prefab (horizontal or vertical) is chosen by the device screen.
  The banner checks `IsSubscribed` itself: it is not shown while the subscription is
  active, and an open banner closes as soon as `IsSubscribed` turns true (purchase,
  restore or reconcile). It waits up to 10 seconds for the subscription state (the Amazon
  reconcile on a device), so a subscriber never sees it flash at startup. `onClosed`
  reports whether the subscription is active. Placements and their sprites are configured per
  subscription in SDK Settings → In-App Purchase → Subscription Banner and stored in
  `Assets/AMZNGoDSDKGenerated/Resources/AMZNGoDSDK/SubscriptionBanners.asset` (moved out
  of Resources while the module is disabled). The prefabs are module templates generated
  into the same folder while In-App Purchase is enabled.
- Every backend event (`first_open`, `cp_*`, `mediation_*`, `iap_link`,
  `attribution`) carries `sdk_version` and `app_version` (`Application.version`)
  as JSON strings immediately before `ts`.
- One-click debug APK build: **Сохранить и собрать APK** in `AMZN GoD > SDK Settings`
  saves the settings, asks for the Analytics App Type when it is not set,
  switches the project to Android, installs and verifies module dependencies
  and Android build tools (including EDM Force Resolve), runs the same checks as
  the build hooks, and builds an APK signed with Unity's debug keystore into
  `Builds/Android`. Progress survives domain reloads. CI entry point:
  `-executeMethod AMZNGoDSDK.Editor.OneClickAndroidBuildCli.Run` (see README).

### Fixed

- Debounce Cross-Promo banner taps. A second tap on the same banner within 2.5
  seconds (the up to 1.5 s wait before the store opens, plus one second) no
  longer sends a second `cp_click` or opens the store twice.
- A non-finite revenue passed to the manual `TrackMediationImpression` overloads
  is sent as `-1` instead of a bare `NaN`/`Infinity` literal, which made the body
  invalid JSON.
- Firebase Remote Config fetches on Android again. Firebase could throw
  `ArgumentOutOfRangeException` from `EnsureInitializedAsync` while building
  `ConfigInfo` after native initialization succeeded, which skipped the fetch on
  every launch. The SDK now ignores that exception, continues with the fetch and
  takes fetch success from the task result instead of reading `ConfigInfo`.

### Upgrade notes

- **Deploy the backend first.** Before any game ships 1.0.9, the backend must
  accept `placement: "banner"`, the `mediation_impression`/`mediation_click`
  events, and an integer `n` (1..1000, absent = 1) on `cp_impression` and
  `mediation_impression`, where `revenue` is the sum for `n` impressions. The
  current production backend rejects `placement: "banner"` and both
  `mediation_*` events with HTTP 400, so the SDK drops them. A backend that only
  strips unknown fields would count each batch as a single impression.
  `sdk_version` and `app_version` are ignored by older backends. The new
  backend stores them on clicks and first opens; it keeps only allowlisted
  top-level fields, so a new field needs a backend change before it is stored.
- **What a batch costs when something goes wrong.** One event now carries up to
  1000 impressions, so:
  - a backend answer of `422 not_stored` (a database error or a database that
    does not answer within 10 s on the counter streams; the SDK treats any
    non-transient 4xx as rejected) drops the whole batch, not one impression;
  - the backend deduplicates banner and MAX batches in its process memory for
    6 hours. A batch re-sent after a lost response more than 6 hours later, or
    after a backend restart or deploy, is counted twice, whole;
  - impressions in a batch that is still open when the player leaves are sent
    on the next launch. A player who never opens the game again never sends
    them (up to 5 minutes of impressions per creative).
- Wire examples are in `Documentation~/README.md`, section "Backend banner
  batching and version fields".

## [1.0.8] - 2026-10-05

### Fixed

- Require Firebase App, Analytics, Crashlytics and Remote Config assemblies
  before enabling the Firebase module's compilation define.
- Keep exported Android Gradle wrappers on 8.13 with its pinned SHA-256 and
  apply the AGP profile after MAX's Android postprocessor.
- Handle empty UPM scoped registries without invalid JSON. Resolve AppHud
  templates from physical package paths and remove SDK-owned dependencies
  when the feature, AppMetrica module or SDK is disabled.
- Hide CP and MAX banners behind fullscreen ads and hidden Unity UI; preserve
  the game's CanvasGroup state instead of overwriting it each frame.
- Reserve the analytics queue for regular events by limiting banner impressions
  to 10 of 50 entries. Persist CP clicks before waiting for the device ID and
  run ExoPlayer backend click tracking independently of Adjust requests.
- Revalidate Fire advertising IDs on startup and foreground, reject stale/zero
  cached IDs, and include the current identity in IAP/attribution deduplication.
- Isolate concurrent iOS Adjust getter callbacks, including timeout variants,
  by request ID across the managed/native bridge.
- Preserve IAP retry/watchdog deadlines when the SDK object is deactivated;
  reject expired responses and isolate reentrant Restore completion callbacks.
- Avoid claiming an existing game pause or restoring a stale time scale after
  the game has resumed while offline.
- Fix MAX banners to standard dp sizes (320 x 50 on phones, 728 x 90 on
  tablets), disabling adaptive height and screen-wide stretching. Expose
  `StandardBannerSizeDp` and document density/render-aware UI reservation;
  retain Cross-Promo's 396 x 80 size and scaling.
- Allow Android-only MAX replacement when legacy adapters declare iOS CocoaPods
  or leave iOS native files. Update only Android UPM adapters, preserving
  settings and the existing backup/restore flow.
- Use `placement: "banner"` for AppMetrica cross-promo banner clicks, matching
  the backend. Keep the `crosspromo_banner_click` event name unchanged.
- Track MAX banner clicks, impressions and revenue across analytics channels;
  use revenue callbacks for impressions and retain late callbacks after hide.
- Keep analytics `placement` canonical (`interstitial`, `rewarded`, `banner`)
  across cross-promo, MAX custom/backend events and native revenue reports.
  Custom MAX placement settings apply only to MAX shows. Preserve original
  tracking signatures and unknown-placement payload behavior.
- Send cross-promo banner impressions and clicks to the backend with
  `placement: "banner"`. Start backend click tracking before redirect, with
  up to 1.5 seconds of waiting and tracking hosted on the persistent module.
- Verify every split APK from the current Android build report; distinguish
  Gradle export from a directory containing completed APKs.
- Preserve allowed Gradle dependencies with prohibited transitive exclusions,
  Maven group identity in map notation and multiline comment boundaries.
- Restrict prohibited MAX package cleanup to Android and preserve iOS packages,
  CocoaPods declarations and shared legacy files during Android cleanup.

### Changed

- Read Fire advertising ID directly from Fire OS settings after reading the
  advertising opt-out preference; use Adjust only if system access fails.
  ID use remains limited to conversion tracking and reporting.
- Cache SDK Settings dependency status and refresh it after relevant changes,
  keeping repeated package and file checks out of window rendering while
  preserving unsaved settings and dependency retry controls.
- Automatically remove prohibited Android SDK dependencies and known carriers
  (ironSource, Unity Ads, AppMetrica Fyber revenue bridge and MAX Quality Service).
  Verify final APK/AAB DEX definitions and references after every Android build;
  fail the build if prohibited types remain. Applies even with AppLovin disabled.
  See `Documentation~/AMAZON-SDK-CLEANUP.md`.
- Run synchronous cleanup before every Android build: sanitize custom Gradle
  templates and exclude recognized native plugins, then continue the same
  build without a UPM cleanup/retry cycle. Preserve source libraries and
  back up changed templates; defer package synchronization until after builds.

- Retain Unity 2022.3 and update Android dependencies for API 24: MAX Unity
  8.6.6 / Android 13.6.4 with 16 allowed adapters pinned, Firebase 13.17.0,
  Adjust 5.8.0, AppMetrica Unity 6.10.0 / Android 8.5.1 and EDM4U 1.2.189.
- Automatically prepare dependencies of enabled modules and the Android build
  tools. Use AGP 8.13.2, Gradle 8.13, a separate JDK 17 and compileSdk 36 while
  preserving Unity's bundled JDK/SDK/NDK and the project's target API.
- Raise the Android minimum to API 24 when MAX is enabled and remove the old
  generated R8/Kotlin overrides. See `Documentation~/ANDROID-DEPENDENCIES.md`.
- Stop installing HyprMX and Maio, which MAX 8.6.6 removes as obsolete networks.

### Added

- Import the Unity IAP product catalog from SDK Settings without requiring
  Unity Purchasing. Prefer AmazonApps store IDs, preserve existing products
  and skip duplicate SKUs; set subscription terms and save the draft to apply.
- Switch the Cross-Promo banner to a bottom-center MAX banner after JSON
  interstitial/rewarded caps are exhausted. Keep CP when MAX is not ready;
  expose a default-off debug override for testing cap exhaustion.
- Install Google AdMob with the required MAX Android adapters and configure
  its Android App ID in SDK Settings. Validate the effective ID before builds;
  an empty SDK field preserves an existing MAX Integration Manager value.
- Configure the built-in Adjust startup Remote Config key in SDK Settings → Firebase.
  Existing configs retain `adjust_enable`; each custom key keeps its own offline decision cache.
- Configure AppLovin interstitial and rewarded AD Placements in SDK Settings.
  Pass them to MAX shows; SDK analytics and revenue reports retain canonical
  placement values. Empty or missing settings retain
  the existing `interstitial` and `rewarded` defaults.

### Upgrade notes

- Install the stable channel from `#Releases` or pin `#v1.0.8`. This release
  includes the changes shipped in `v1.0.8-beta.1` and `v1.0.8-beta.2`.
- Unity 2022.3 remains supported. The enabled MAX stack requires Android API
  24, 16 adapters plus MAX core, and a valid AdMob Android App ID. See
  `Documentation~/ANDROID-DEPENDENCIES.md` before updating a consumer project.
- Legacy Unity Video Player was excluded from the final review fixes. Its
  known reward-callback issue remains; the detailed scope and limitations are
  in `Documentation~/Reviews/2026-10-05/FIXES.md`.
- Validation: 30 isolated C# compiler invocations passed with Unity
  2022.3.60f1, including module-toggle variants and the managed iOS Adjust
  bridge. Full Android/iOS builds, Unity runtime and device checks were not
  rerun for this release; the iOS native bridge still needs Xcode validation.

## [1.0.7] - 2026-09-22

### Fixed

- Synchronize the AppLovin SDK key from SDK Settings to MAX settings when
  saving, after Editor reload and before Android or iOS builds. This prevents
  Quality Service from failing Android builds with an empty SDK key when the
  key is already configured in SDK Settings. Preserve the MAX key when the
  SDK Settings key is empty; keep MAX optional.

### Changed

- Enable Firebase Remote Config by default for new SDK settings so the built-in
  `adjust_enable` startup flag works without adding constants through the
  Firebase module UI. Preserve explicitly saved Remote Config preferences.
- Replace the manual Adjust flag constants button with built-in flag guidance
  and document the required Firebase Console string value and startup behavior.

## [1.0.6] - 2026-09-22

### Fixed

- Automatically replace previously saved Cross-Promo Config URLs with
  `https://amzngod.space/master.json` once on SDK upgrade, including in already
  open SDK Settings windows. Persist the migration without requiring Save
  Settings; keep subsequent manual URL changes after migration.
- Fall back to JSON Cross-Promo creatives beyond their display caps when the
  normal JSON pool is exhausted and AppLovin MAX is not ready to accept the
  requested interstitial or rewarded ad. Preserve counters, creative rotation,
  cooldowns, filtering and existing reward callbacks; ready MAX ads retain
  priority after the normal JSON pool is exhausted.
- Preserve the full creative pool and preload the next JSON fallback after
  display caps are reached. Prevent fallback from opening over an active MAX
  ad or after an asynchronous failure of an already accepted MAX show.

## [1.0.5] - 2026-09-21

### Added

- Firebase Remote Config A/B testing with string groups, local control defaults,
  group callbacks, runtime group lookup and exposure events.
- Configure tests, groups and the default group in SDK Settings; generate C#
  constants when saving and register the configured tests at SDK startup.
- Built-in `adjust_enable` string flag (`true` / `false`) checked before Adjust
  initialization. The decision is fixed for the application session, with a
  bounded startup wait and cached or local defaults when fetching fails.

### Changed

- Show `https://amzngod.space/master.json` as the editable Cross-Promo default
  when settings are new or empty; preserve existing custom URLs.

### Fixed

- Skip Adjust events, attribution and ad revenue until Adjust is initialized,
  including when its startup is disabled through Remote Config.
- Remove the obsolete `MaxSdk.Scripts` assembly reference from the AppLovin module.

## [1.0.4] - 2026-09-08

### Fixed

- Restore SDK Editor compilation with Cross-Promo enabled by explicitly
  referencing the Core assembly used by the Cross-Promo cap debug tools.

## [1.0.3] - 2026-09-08

### Added

- Select per-game Cross-Promo creative configs through a shared master JSON,
  while retaining support for direct creative config URLs.
- Support fixed creative positions in Cross-Promo video rotation.

### Fixed

- Ignore old Gradle build outputs and caches when checking disabled SDK modules.
- Preserve shared Android libraries and vendor manifest components, including
  AppLovin required by Appodeal; limit cleanup to explicitly SDK-owned code.
  Dependency resolution remains under the consuming project's control.
- Ignore Cross-Promo creative caps when the AppLovin module is disabled.
- Detect locked or read-only Firebase files before downloading or replacing the
  SDK, and explain when a full Unity Editor restart is required.
- Roll back only attempted Firebase file changes and skip files already matching
  the backup, avoiding false incomplete-rollback errors for unchanged native DLLs.

## [1.0.2] - 2026-09-07

### Changed

- Move the advertising banner into the optional CrossPromoBanner sample. The
  SDKPrefab initializes the Cross-Promo manager without creating a banner.

### Fixed

- Remove the legacy Cross-Promo banner template that shared a GUID with
  existing project banners; give the remaining module templates unique GUIDs.

## [1.0.1] - 2026-09-07

### Added

- Install Firebase Unity 12.8.0 (Analytics, Remote Config and Crashlytics)
  directly from SDK Settings, with backups and rollback on installation errors.
- Separate replacement buttons for Firebase and AppLovin MAX 8.6.3; replacement
  is disabled when the required SDK version is already installed.
- AppLovin mediation module, ad routing and analytics, Android build guards,
  and installation of allowed Android adapters with required version pins.
- Per-creative cross-promo display limits and an editor counter reset tool.

### Fixed

- Exclude iOS-only CSJ, Pangle and Tencent GDT packages from Android adapter
  installation. Install adapters in one UPM operation and roll back only
  dependencies actually added to the project manifest.
- Preserve AppLovin packages, versions and settings while its module is disabled;
  serialize module synchronization with SDK installation and replacement.
- Preserve disabled Firebase dependency files during SDK replacement, include
  Remote Config in dependency switching, and exclude external Firebase native
  plugins from builds when the module is disabled.
- Keep disabled modules out of builds, including their resources, native
  plugins, managed assemblies and dependencies; support prefab import while
  modules are disabled.
- Correct installer asset GUIDs and release extraction on long Windows paths.

## [1.0.0] - 2026-08-23

First release distributed through Unity Package Manager.

### Added

- UPM package distribution: install via git URL from the `Releases` branch
  (`https://github.com/Amazon-GoD/AMZNGoDSDK.git#Releases`) or pin a version
  with `#vX.Y.Z`.
- Per-module assembly definitions (`AMZNGoDSDK.Module.*`) gated by
  `AMZN_<MODULE>_ENABLED` define constraints; the core facade
  (`AMZNGoDSDK.Core`) compiles against whichever modules are enabled.
- `NativePluginRegistry` + `NativePluginBuildFilter`: native plugins
  (.jar/.aar/.so/.mm/.java) of disabled modules are excluded from builds via
  `PluginImporter.SetIncludeInBuildDelegate` — works inside immutable UPM
  packages without touching `.meta` files.
- `EdmDependencyGenerator`: EDM4U dependency templates of enabled modules are
  merged into a single generated
  `Assets/AMZNGoDSDKGenerated/Editor/AmznGoDSdkDependencies.xml` in the
  consumer project; regenerated automatically whenever module toggles change
  and before every build.
- Firebase module is a regular visible module with its own asmdef
  (`AMZNGoDSDK.Module.Firebase`).

### Changed

- Module toggles are now defines-only (SDK Settings window writes
  `AMZN_*_ENABLED` scripting defines). The legacy folder-rename toggle
  mechanism (`Module~` hiding) has been removed — it cannot work inside an
  immutable UPM package.
- Minimum supported Unity version raised to 2022.3.
- Dependencies audit: the package depends on `com.unity.ugui`,
  `com.unity.textmeshpro` and the required built-in engine modules
  (`androidjni`, `imageconversion`, `unitywebrequest`,
  `unitywebrequesttexture`, `video`). `com.unity.purchasing` and
  `com.unity.services.core` were removed — the SDK does not reference them
  (in-app purchases use the vendored Amazon Appstore IAP SDK).

### Fixed

- AppMetrica Android bridge build guard now finds the bridge `.java` sources
  when the SDK is installed as a UPM package (it scanned only `Assets/`
  before and failed every Android build with AppMetrica enabled).
- Adjust manifest preprocessor no longer throws `DirectoryNotFoundException`
  into the build log of consumer projects that have no
  `Assets/Plugins/Android/AndroidManifest.xml`.
- Orphan `.meta` files of empty folders no longer ship in the release tree
  (removed the import warnings `A meta data file exists but its folder can't
  be found`).

### Removed

- `DependencyPreprocessor` (moved XML files inside the SDK folder during
  builds — incompatible with immutable packages), replaced by the EDM
  template generator.
- `ModuleFolderManager`, `ModuleFolderWindow`, `ModuleFilesWrapper`,
  `AutoWrapAllFiles` (folder-rename toggle machinery).
