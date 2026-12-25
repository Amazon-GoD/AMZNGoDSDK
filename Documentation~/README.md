# AMZN GoD SDK

A unified interface for managing all essential SDKs — Analytics, Advertising,
Cross-Promo and In-App Purchases — in Amazon Appstore projects.

## Requirements

- Unity **2022.3 LTS** or newer.
- Android build support (the SDK targets Amazon Appstore devices).
- [External Dependency Manager for Unity (EDM4U)](https://github.com/googlesamples/unity-jar-resolver)
  installed in the consumer project — it resolves the Android/iOS dependencies
  that the SDK generates. Install it via UPM git URL:
  `https://github.com/googlesamples/unity-jar-resolver.git?path=upm`.
- `com.unity.ugui`, `com.unity.textmeshpro` and the required built-in engine
  modules (`androidjni`, `imageconversion`, `unitywebrequest`,
  `unitywebrequesttexture`, `jsonserialize`, `video`) are pulled in
  automatically as package
  dependencies.
- Firebase module only: the consumer project must contain the Firebase Unity
  SDK (Analytics/Crashlytics) — it is not bundled with this package. Install
  it **before** enabling the module: without it the SDK refuses to set the
  define (console warning `dependencies are missing — skipping define`), and
  forcing `AMZN_FIREBASE_ENABLED` manually fails compilation with
  `CS0246: 'Firebase' could not be found`.

## Installation

Add the package to `Packages/manifest.json` (or through
`Window > Package Manager > + > Add package from git URL...`):

```json
{
  "dependencies": {
    "com.amzngod.amzngodsdk": "https://github.com/Amazon-GoD/AMZNGoDSDK.git#Releases"
  }
}
```

- `#Releases` — always the latest release.
- `#vX.Y.Z` (currently `#v1.0.16`) — pin an exact release version.

Version 1.0.16 adds a
[remote switch for ads and subscriptions](#remote-switch-for-ads-and-subscriptions):
one Firebase Remote Config parameter turns both off, and `ShowRewarded` then
grants the reward without an ad. Games that share one Firebase project need
their own parameter name each. The rotation of subscription banners continues
between launches and skips subscriptions without images, and Firebase starts
without Google Play services.
Version 1.0.15 told installs without a Fire ID apart in analytics: their
events carry `install_id` and, on an Amazon Kids child profile,
`child_profile` (see
[Analytics persistence and identity](#analytics-persistence-and-identity)).
Games need no changes; the backend ignores the two fields until it is taught
to store them.
Version 1.0.14 added the `10s_cross` field of the creative JSON (cross-promo
video close button at the 10th second), the **Banner Sources** checkboxes in
SDK Settings and removed the 32-bit native library from the Amazon IAP module,
which now builds for ARM64.
Version 1.0.13 added a per-provider banner switch (`SetBannerProviderEnabled`).
Version 1.0.12 fixed hiding of the cross-promo banner when the AppLovin MAX
banner takes its place and added [banner controls](#banner-controls) and the
subscription banner close-button delay setting. None of them has backend changes.
Version 1.0.11 added the game profile to first_open: when upgrading from 1.0.10
or older, deploy the backend first and enter the game's keys in its card on
**Игры** («Ключи сборки»). When upgrading from 1.0.8, also read the Upgrade
notes of 1.0.10 and 1.0.9 in [the changelog](../CHANGELOG.md).

The repository is public: the package installs over HTTPS without GitHub
credentials. Never commit keys or a game's configs to it, in any branch, test
or document: `google-services.json`, `google-services.xml`, `amzn_god_sdk.json`
and `AppLovinSettings.asset` are in `.gitignore`, and the release-tree check
refuses them.

After the first import the **Setup Wizard** (`AMZN GoD > Setup Wizard`) opens
and guides you through the initial configuration. The configuration file is
stored in your project at `Assets/Resources/amzn_god_sdk.json` and is never
touched by package updates.

### SDK prefab (sample)

The configured SDK prefab ships as a package sample: open
`Window > Package Manager`, select **AMZN GoD SDK**, expand **Samples** and
import **SDKPrefab**. Drop `AmznGoDSDK.prefab` into your boot scene.

The sample prefab contains only the permanent SDK core and Unity's neutral
`EventSystem` components. Optional module components are attached at runtime
only when their `AMZN_<MODULE>_ENABLED` define is compiled. This makes it safe
to keep the same prefab in a scene while modules are switched on and off.

## Module toggles

Open `AMZN GoD > SDK Settings`. Enabling/disabling a module:

- adds/removes the module's `AMZN_<MODULE>_ENABLED` scripting define — the
  module's assembly (asmdef with define constraints) compiles only when
  enabled;
- excludes the module's native plugins (.jar/.aar/.so) from builds while it is
  disabled;
- regenerates `Assets/AMZNGoDSDKGenerated/Editor/AmznGoDSdkDependencies.xml`
  so EDM4U resolves only the dependencies of enabled modules.
- creates module-owned UI prefabs under
  `Assets/AMZNGoDSDKGenerated/Resources/AMZNGoDSDK` only while the owning
  assembly is enabled. Disabling InternetConnection, Cross-Promo or
  InGameDebugConsole removes its generated prefab before the define is
  removed, preventing stale serialized components and excluding the resource
  from the Player. If none remain, the generated `Resources` folder is removed
  as well.

No files are moved or renamed inside the package — toggles are fully
compatible with the immutable UPM package cache.

The optional AppMetrica AppHud feature also manages its generated
`Assets/Editor/AppMetricaAppHudAdapterDependencies.xml`. Disabling AppHud,
AppMetrica or the SDK removes the owned file. Custom dependencies belong in a
separate XML; an edited legacy file is preserved and reported for migration.

EDM4U picks up the generated dependencies file automatically: on the first
Android resolve it enables `Assets/Plugins/Android/mainTemplate.gradle` (plus
`gradleTemplate.properties` / `settingsTemplate.gradle`) in the consumer
project and injects the Maven dependencies of the enabled modules there.

### AppLovin AD Placements

In `AMZN GoD > SDK Settings > AppLovin > AD Placements`, set separate
Interstitial and Rewarded placement names for MAX reporting. Save Settings
stores them in the SDK config and uses them for MAX shows. These names are
separate from the Ad Unit IDs and do not change `placement` in SDK events or
the SDK's native Adjust/AppMetrica revenue reports.

Empty values and older configs use `interstitial` and `rewarded` respectively.
Leading and trailing whitespace is removed.

### AppLovin banner layout

MAX banners use a fixed standard size in density-independent pixels (dp):
320 x 50 on phones and 728 x 90 on tablets, exposed as
`AppLovinModule.StandardBannerSizeDp`. Banner creation disables adaptive
height and explicitly sets the standard width so the banner is not stretched
across the screen.

The Cross-Promo/MAX banner controller respects fullscreen ads, disabled Unity
Canvas/Image components and transparent CanvasGroups in the banner hierarchy.
Unity allows one CanvasGroup per GameObject, so the controller shares the
banner's CanvasGroup with the game: it zeroes the group only while MAX owns the
slot and restores the values the game set (including a fade in progress) when
the cross-promo creative returns. Native MAX banners are shown or hidden;
partial Unity alpha does not apply a corresponding fade to the native view.

### Banner controls

The banner slot is driven from `AmznGoDSDKCore.Instance`. All switches live on
the SDK object, so they survive scene changes and apply to every banner
instance.

| Member | Purpose |
|---|---|
| `SetCrossPromoBannerEnabled(bool)` / `IsCrossPromoBannerEnabled` | Master switch. `false` hides both the cross-promo creative and the MAX banner. |
| `SetBannerProviderEnabled(BannerProvider, bool)` / `IsBannerProviderEnabled(BannerProvider)` | Switch one provider off and keep the other: `CrossPromo` off leaves only the MAX banner, `AppLovin` off leaves only the cross-promo banner. |
| `SetAppLovinBannerFallbackEnabled(bool)` / `IsAppLovinBannerFallbackEnabled` | Allow or forbid replacing the cross-promo banner with MAX after the caps are exhausted. Same switch as `SetBannerProviderEnabled(BannerProvider.AppLovin, ...)`. |
| `SetAppLovinBannerPosition(AppLovinBannerPosition)` / `AppLovinBannerPosition` | Screen anchor of the MAX banner: `BottomCenter`, `TopCenter`, `BottomLeft`, `BottomRight`, `TopLeft`, `TopRight`. |
| `CurrentBannerProvider` / `OnBannerProviderChanged` | What the slot shows now: `None`, `CrossPromo` or `AppLovin`. |

Defaults for the position and the providers are set in
`AMZN GoD > SDK Settings > AppLovin` (**Banner Position** and **Banner
Sources**: the **Cross-Promo Banner** and **AppLovin Banner** checkboxes, the
latter is the former **Banner Fallback**). With **Cross-Promo Banner** off the
MAX banner is shown from the start, without waiting for the cross-promo caps.
Configs saved by older SDK versions keep `BottomCenter` with both sources on.

The MAX banner is a native view drawn above all Unity UI. A popup or a
fullscreen panel of the game does not cover it, and the controller cannot
detect that the banner is visually obscured. Hide the slot explicitly on such
screens:

```csharp
var sdk = AmznGoDSDKCore.Instance;

sdk.SetCrossPromoBannerEnabled(false);   // shop opened
// ...
sdk.SetCrossPromoBannerEnabled(true);    // shop closed
```

To turn off one provider only:

```csharp
// Only the AppLovin MAX banner: the cross-promo creative is never shown.
sdk.SetBannerProviderEnabled(BannerProvider.CrossPromo, false);

// Only the cross-promo banner: never replaced by MAX.
sdk.SetBannerProviderEnabled(BannerProvider.AppLovin, false);
```

With the cross-promo creative off, MAX takes the slot right away, without
waiting for the cross-promo caps. If MAX cannot serve (module disabled, no
Banner Ad Unit, still loading, no fill) the slot stays empty and
`CurrentBannerProvider` is `None`. Both providers off hides the slot. These
switches are independent of `SetCrossPromoBannerEnabled`, which hides the slot
regardless of them. Interstitial and rewarded ads are not affected.

The cross-promo banner is Unity UI and stays where its RectTransform puts it;
the MAX banner is anchored to the screen. When the cross-promo banner is not
at the bottom, give MAX the matching anchor and move the game UI when the
provider changes:

```csharp
sdk.SetAppLovinBannerPosition(AppLovinBannerPosition.TopCenter);

sdk.OnBannerProviderChanged += provider =>
{
    // AppLovin is reported once MAX has an ad on screen, not when it is requested.
    topBar.SetBannerReserve(provider == BannerProvider.AppLovin);
};
```

The slot is also hidden while the SDK's own fullscreen subscription banner
(`ShowSubBanner`) is open. The switches above keep their values.

While MAX is loading its first ad, or has no fill, the cross-promo creative
stays on screen and `CurrentBannerProvider` is `CrossPromo`; the slot is never
left empty. `SetAppLovinBannerPosition` applies immediately when the MAX banner
exists and otherwise on its next appearance.

Game-side UI reservation should use `MaxSdk.GetBannerLayout(adUnitId)` once
its width and height are positive, and the standard size while the layout is
empty. MAX returns a top-left-origin rectangle in dp. The example below
converts it to bottom-left-origin Unity `Screen` pixels, accounting for
screen density and reduced render resolution:

```csharp
#if AMZN_APPLOVIN_ENABLED
using AMZNGoDSDK.Runtime;
using UnityEngine;

public static class MaxBannerLayout
{
    public static Rect GetScreenRect(string bannerAdUnitId)
    {
        if (Screen.width <= 0 || Screen.height <= 0)
            return Rect.zero;

        var density = Mathf.Max(0.1f, MaxSdkUtils.GetScreenDensity());
        var displayWidth = Display.main.systemWidth;
        var displayHeight = Display.main.systemHeight;
        if (displayWidth <= 0 || displayHeight <= 0)
        {
            displayWidth = Screen.width;
            displayHeight = Screen.height;
        }

        // Some devices report the display dimensions in the native orientation.
        if ((displayWidth > displayHeight) != (Screen.width > Screen.height))
        {
            var temporaryWidth = displayWidth;
            displayWidth = displayHeight;
            displayHeight = temporaryWidth;
        }

        var scaleX = density * Screen.width / displayWidth;
        var scaleY = density * Screen.height / displayHeight;
        var layout = MaxSdk.GetBannerLayout(bannerAdUnitId);
        if (layout.width > 0f && layout.height > 0f)
        {
            return new Rect(layout.x * scaleX,
                Screen.height - layout.yMax * scaleY,
                layout.width * scaleX, layout.height * scaleY);
        }

        var sizeDp = AppLovinModule.StandardBannerSizeDp;
        var width = Mathf.Ceil(sizeDp.x * scaleX);
        var height = Mathf.Ceil(sizeDp.y * scaleY);
        var safeArea = Screen.safeArea;
        return new Rect(safeArea.center.x - width * 0.5f, safeArea.yMin,
            width, height);
    }
}
#endif
```

Call this only while MAX is initialized, the banner is intended to be visible,
and its ad unit ID is valid. Recalculate when the banner layout, orientation,
safe area or render resolution changes. The returned rectangle uses render
screen pixels; convert it further if the reserving UI uses local Canvas
coordinates.

Apply these dimensions and calculations only to MAX. Cross-Promo remains
396 x 80 with its existing scaling. Consumer-game layout scripts are not part
of this SDK; adapt their MAX reservation path using the example above.

MAX reference: [banner sizes and layout](https://support.applovin.com/en/max/unity/ad-formats/banner-and-mrec-ads).

### Remote switch for ads and subscriptions

One Firebase Remote Config parameter, `monetization_enable` by default
(`AMZN GoD > SDK Settings > Firebase > Monetization Remote Config Key`), turns
off all ads (video, rewarded, the cross-promo and MAX banners) together with
subscriptions (`ShowSubBanner` and new subscription purchases). Set it to
`false` in the Firebase console; it applies from the next launch. Without the
parameter everything is on. Players who already subscribed keep their access.

`ShowRewarded` called while ads are off shows nothing and grants the reward at
once (`onRewarded`, then `onClose`), so rewarded buttons can stay. The SDK
cannot see the game's own subscription UI: hide it by
`AmznGoDSDKCore.IsMonetizationEnabled` and `OnMonetizationChanged`. Startup
order, offline behaviour and an example are in
`Runtime/Modules/Firebase/MonetizationRemoteConfig.md`.

### Advertising event fields

`placement` identifies the kind of advertising location in all SDK-generated
cross-promo and MAX events: `interstitial`, `rewarded`, or `banner`. It is
determined by the actual show/callback path, including requests, no-fill and
errors. Configurable MAX placement names cannot override these values.
`network_placement` remains the mediated network's identifier in MAX custom
events; `ad_unit` remains its ad unit ID.

Backend `cp_impression`, `cp_click`, `mediation_impression`, and
`mediation_click` use the same placement values as custom events. Native MAX
revenue reports use them in Adjust `AdRevenuePlacement` and AppMetrica
`AdPlacementName`; AppMetrica also receives the matching `AdType`, including
`Banner`. No additional format field is sent. MAX banners use the fixed
placement `banner`, set in MAX immediately after banner creation.

MAX banner clicks emit `mediation_banner_clicked` and backend
`mediation_click`. Each banner revenue callback, including auto-refreshes,
emits `mediation_banner_displayed`, `mediation_ad_revenue`, native revenue
reports, and counts one impression toward the next batched backend
`mediation_impression` (see [Backend banner batching and version
fields](#backend-banner-batching-and-version-fields)). Loading, showing or hiding
the banner does not synthesize an impression. Late revenue after hiding is
retained. Load errors emit `mediation_banner_load_failed` in AppMetrica with
`placement`, `ad_unit`, `reason`, and `error_code` when available.
Displayed/clicked custom events follow the existing AppMetrica/Adjust routing.
Banner callbacks for other ad unit IDs are ignored.

Public tracking methods retain their original signatures. When calling them
manually, pass `interstitial`, `rewarded`, or `banner` as `placement`. Legacy
cross-promo calls without a known placement still omit the field; mediation
retains its existing string field (`null` becomes `""`). Unknown sources are
not automatically classified as interstitial.

For example, a MAX rewarded click includes the following, regardless of the
MAX placement name configured for its show:

```json
{
  "event_name": "mediation_click",
  "placement": "rewarded"
}
```

This is a field excerpt; other existing event fields are unchanged. Aggregate
cross-promo and MAX events by `placement`. `first_open` and Adjust tracking
URLs are unchanged.

MAX API references: [banner callbacks](https://support.applovin.com/en/max/unity/ad-formats/banner-and-mrec-ads)
and [placement configuration](https://support.applovin.com/en/max/unity/overview/advanced-settings).

### Backend banner batching and version fields

Since 1.0.9 banner impressions are not sent to `POST /v1/events` one by one.
The visibility rules that decide whether a Cross-Promo banner rotation counts
as an impression are unchanged; only counted impressions are aggregated.

- **Cross-Promo banner:** counted impressions are aggregated per
  `paid_app_id` and sent as one `cp_impression` with `placement: "banner"` and
  `"n": <count>`.
- **MAX banner:** revenue callbacks are aggregated per `network`, `ad_unit` and
  `revenue_precision`, and sent as one `mediation_impression` with
  `placement: "banner"`, `"n": <count>`, and `revenue` = the **sum** in USD for
  those `n` impressions. Impressions whose revenue is unknown (MAX reports `-1`;
  also NaN, infinity, a negative value or more than 10 USD for one impression)
  are counted in a separate batch sent with `"revenue": -1`, so a batch's
  `revenue` always covers all of its `n` impressions.
- Interstitial and rewarded impressions, every click (`cp_click`,
  `mediation_click`) and all other events are still sent one per occurrence,
  without `n`.

A batch closes 5 minutes after its first impression. It closes earlier only
when it reaches 1000 impressions, when the UTC day changes (a batch never spans
two UTC days), when the device clock moves back, and on quit. Focus loss and
pause do not close open batches: they happen on every full-screen ad, purchase
dialog and store visit, and closing every key each time would send almost as
many requests as 1.0.8. A pause only queues batches whose 5 minutes are already
up, so they are in the pause flush. The banner rotates through every creative
of the config, so each `paid_app_id` is its own key: with K creatives the
Cross-Promo banner sends about K/5 requests per minute (8 creatives: about 1.5
per minute, against 7.5 in 1.0.8). Open batches are checked every 5 seconds, so
a batch also closes after the banner has been hidden. Its `ts` is the time of
its first impression; each batch gets a new `event_id`, and a retry of the
same batch reuses it.

The 5-minute window closes a batch only while the device is online and while no
earlier banner event waits undelivered in the queue (in flight, or kept after a
transient failure). Otherwise impressions keep accumulating in the open batch
instead of producing more queued events.

Pending batches are persisted in PlayerPrefs (`amzn_banner_impression_batches`)
after every impression, so a pause, process kill or crash does not lose counts:
batches still open when the process dies are sent after the next launch. A
batch moves from that store into the event queue in a single PlayerPrefs write,
and only into a free banner slot of the queue (10 slots, oldest batch first), so
queuing a batch never evicts a batch already queued; the others wait in the
store. The store holds at most 64 batches; past that the oldest one is dropped
with a warning, which only happens after days without delivery. An impression
counted before the Fire ID resolves joins the batch for the identity resolved
in the same session. One left from a previous process is sent as
`unattributed`, matching how queued events are handled. Disabled Analytics does
not aggregate banner impressions.

What can still lose or double-count banner impressions, now a whole batch (up
to 1000 impressions) at a time:

- The backend answers `422 not_stored` when it cannot write a banner or MAX
  counter (a database error, or no database answer within 10 seconds; it never
  answers 5xx for these, so they cannot stall the queue). The SDK treats any
  non-transient 4xx as rejected and drops the batch.
- When 50 regular events fill the queue (a long backend outage with many
  clicks), queued banner events still yield to them, as in 1.0.8.
- The backend deduplicates banner and MAX batches by `event_id` in its process
  memory for 6 hours. A batch re-sent after a lost response more than 6 hours
  later, or after a backend restart or deploy, is counted twice.
- A player who never opens the game again never sends the batches that were
  still open (up to 5 minutes of impressions per key).
- Not a loss, but late: the backend never rejects a batch for its age and counts
  it on the UTC day of its `ts` (the first impression). A batch that arrives
  days later (offline, or left open until the next launch) lands on that past
  day, and reports that already read that day see it only after a re-sync.

Every event the SDK builds also carries `sdk_version` (the package version,
`AmznGoDSDKCore.SdkVersion`) and `app_version` (`Application.version`) as
strings, immediately before `ts`. Field order is fixed:

```json
{"event_name":"cp_impression","event_id":"5e0c2a4f9b7d4c1e8a3f6b2d9c0e1f47","paid_app_id":"com.example.paid","donor_app_id":"com.example.donor","device_id_hash":"<64 hex | unattributed>","placement":"banner","n":7,"sdk_version":"1.0.9","app_version":"2.7.9","ts":1791480000000}
{"event_name":"mediation_impression","event_id":"0b6f1d2c3e4a4b5c9d8e7f6a5b4c3d2e","app_id":"com.example.donor","device_id_hash":"<64 hex | unattributed>","network":"AppLovin","ad_unit":"abcd1234abcd1234","placement":"banner","revenue":0.000912,"revenue_precision":"exact","n":2,"sdk_version":"1.0.9","app_version":"2.7.9","ts":1791480000000}
{"event_name":"cp_click","event_id":"9a8b7c6d5e4f40312a1b0c9d8e7f6a5b","paid_app_id":"com.example.paid","donor_app_id":"com.example.donor","device_id_hash":"<64 hex | unattributed>","placement":"banner","sdk_version":"1.0.9","app_version":"2.7.9","ts":1791480000000}
```

The backend must accept `n` (an integer from 1 to 1000; absent means 1) on
`cp_impression` and `mediation_impression`, treat `revenue` of a
`mediation_impression` as the sum for `n` impressions, accept
`placement: "banner"`, and accept `mediation_*` events. Deploy such a backend
before shipping 1.0.9 in a game: a backend that rejects `banner` drops the
batches, and one that ignores `n` counts each batch as a single impression.
Unknown top-level fields such as `sdk_version` and `app_version` are ignored by
older backends. The backend that accepts `n` stores them on clicks and first
opens (`events_raw.extra`). It keeps only allowlisted top-level fields
(`sdk_version`, `app_version`, `unity_version`, `os_version`, `build`,
`locale`) and only short version-like values, so a new field needs a backend
change before it is stored.

Cross-Promo banner taps are debounced: a second tap on the same banner within
2.5 seconds is ignored (the store opens up to 1.5 seconds after the tap while
the click is being tracked, and nothing is visible until then), so it neither
sends a second `cp_click` nor opens the store twice.

### Console ID and first_open fields

Since 1.0.10 a new game can map itself in BI (bundle ↔ Adjust token ↔ ASIN)
through one **Console ID** issued by the BI admin on the **Игры** page (with the
game on **+ Добавить игру**, or in an existing game's card), for example
`F000042-0`:

- the letter is the listing type in Amazon: `F` free, `P` paid;
- six digits are the game number, one sequence across all Amazon accounts;
- the number after the dash is the copy: `0` is the original, re-uploads, the
  paid version of a free game and the same game in another account get `1`,
  `2`, … (no leading zeros, up to 999).

Format: `^[FP][0-9]{6}-(0|[1-9][0-9]{0,2})$`. Type the ID in three places (the
admin shows each string with a copy button, after the game is created and in its
card): the Amazon console App title (`F000042-0 Название игры`; customers see the
Display title, which ASO renames),
the Amazon console SKU (the bundle id), and `AMZN GoD > SDK Settings >
Analytics > Console ID`. A game without an ID leaves the field empty and works
as before; an existing game gets one in its card on **Игры** when it moves to
this version.

The SDK Settings window validates the format as you type. Changing the ID
records the Android bundle (Package Name,
`PlayerSettings.GetApplicationIdentifier(BuildTargetGroup.Android)`, even when
another platform is active) in `Analytics.ConsoleIdBundle` and shows
«ID введён для <bundle>». A project copied from a template keeps the
template's ID and bundle stamp, so its build stops until it gets its own ID
(see below).

`free_first_open` / `paid_first_open` carry these top-level fields between
`device_id_hash` and `sdk_version`, in this order; no other event changes. The
last seven are the game profile (since 1.0.11): the keys the build itself
holds, which BI compares with the game's card on **Игры** («Ключи сборки»).

| Field | Sent when | Value |
|---|---|---|
| `console_id` | the Console ID is valid | the ID |
| `adjust_app_token` | the Adjust module is enabled and its key is 12 `[a-z0-9]` characters | the Adjust app token |
| `is_debug` | always | `Debug.isDebugBuild` (true in development builds and in the editor) |
| `installer` | `Application.installerName` matches `^[0-9A-Za-z._+:-]{1,64}$` | e.g. `com.amazon.venezia` |
| `firebase_project_id` | 1.0.11+, Firebase enabled, the APK has the `project_id` string resource | generated by Firebase from `google-services.json`; `^[a-z][a-z0-9-]{4,28}[a-z0-9]$` |
| `firebase_app_id` | 1.0.11+, Firebase enabled, the APK has the `google_app_id` string resource | the app's `mobilesdk_app_id`, lowercase; `^1:[0-9]{1,20}:android:[0-9a-f]{1,40}$` |
| `appmetrica_key_fp` | 1.0.11+, AppMetrica enabled, its key in SDK Settings is a UUID | first 12 hex of SHA-256 of the trimmed lowercase key; the key itself is never sent |
| `applovin_google_app_id` | 1.0.11+, AppLovin enabled, the manifest has `com.google.android.gms.ads.APPLICATION_ID` (MAX writes it only with its Google adapter) | the AdMob App ID, `^ca-app-pub-[0-9]{16}~[0-9]{10}$` |
| `applovin_inter_unit` | 1.0.11+, AppLovin enabled, `AppLovin.InterstitialAdUnitId` is 16 hex | lowercase, `^[0-9a-f]{16}$` |
| `applovin_reward_unit` | 1.0.11+, AppLovin enabled, `AppLovin.RewardedAdUnitId` is 16 hex | lowercase, `^[0-9a-f]{16}$` |
| `applovin_banner_unit` | 1.0.11+, AppLovin enabled, `AppLovin.BannerAdUnitId` is 16 hex | lowercase, `^[0-9a-f]{16}$` |

Example with fake values:

```json
{"event_name":"free_first_open","event_id":"3f2a1b0c9d8e4f7a6b5c4d3e2f1a0b9c","app_id":"com.example.game","app_type":"free","device_id_hash":"<64 hex | unattributed>","console_id":"F000042-0","adjust_app_token":"abcd1234efgh","is_debug":false,"installer":"com.amazon.venezia","firebase_project_id":"example-project","firebase_app_id":"1:000000000000:android:0000000000000000","appmetrica_key_fp":"000000000000","applovin_google_app_id":"ca-app-pub-0000000000000000~0000000000","applovin_inter_unit":"0000000000000000","applovin_reward_unit":"0000000000000000","applovin_banner_unit":"0000000000000000","sdk_version":"1.0.11","app_version":"1.0.0","ts":1791480000000}
```

The profile comes only from the build's static data: string resources and
manifest meta-data read over JNI, and SDK Settings. FirebaseApp, MaxSdk and
AppMetrica are not called, and there are no new settings. A disabled module
sends none of its fields, even when its resources are still in the APK. The
profile is read once per process, only when first_open is actually sent; a
failed read sends first_open without it. In the editor there is no JNI, so the
Firebase fields and `applovin_google_app_id` are absent there. The first_open
log line lists the names of the profile fields (`profile=...`), never their
values.

`first_open` is still sent once per installation and app type, with the same
retry rules; the fields are built on every attempt. The backend stores them in
`events_raw.extra` only after `console_id`, `adjust_app_token`, `is_debug` and
`installer` are on its allowlist: deploy that backend before a game ships
1.0.10, otherwise the fields are dropped and never resent for those installs.
The same holds for the seven profile fields and 1.0.11. An install that updates
from an older version does not send first_open again, so each build reports
its profile only from its new installs.

Build checks (`ConsoleIdBuildGuard`; **Сохранить и собрать APK** runs the same
checks):

- Analytics enabled, Console ID set: a malformed ID, an ID entered for another
  bundle («Console ID вводили для X, а собираете Y. Это копия шаблона? Выдайте
  новый ID»), or a letter that does not match App Type stops the build. If the
  bundle of the same game was changed on purpose, clear the ID and type it
  again. An empty Console ID is only a warning.
- Adjust enabled: a key that is not a 12-character `[a-z0-9]` app token stops
  the build; so does Environment = Sandbox in a non-development build, unless
  **Allow Sandbox in release** (`Adjust.AllowSandboxInRelease`) is on.

### Analytics persistence and identity

The persisted queue holds up to 50 events. At most 10 are banner events:
Cross-Promo banner impressions (`cp_impression`, `placement: "banner"`) and,
since 1.0.9, MAX banner impressions (`mediation_impression`,
`placement: "banner"`). These streams cannot evict clicks, full-screen revenue
or other regular events. Since 1.0.9 a banner batch is queued only into a free
banner slot, so batches do not evict each other either. When 50 regular events
fill the queue, the oldest regular event can still be evicted and a new banner
event is not queued. The existing PlayerPrefs key and payload format are
retained.

Cross-Promo clicks are persisted before waiting for a Fire ID. ExoPlayer starts
backend and Adjust click requests independently and retains its four-second
store-navigation deadline. Banner clicks retain their 1.5-second deadline.
An early click can remain `unattributed` if the process exits before resolution;
queued events are not reassigned to a later session's identity.

Fire ID is freshly validated on startup and foreground. Stale or all-zero
saved IDs are discarded, with no fallback to an unrelated device identifier.
IAP and attribution deduplication includes the validated identity, so the
first corresponding event after an ID reset can be sent again. `first_open`
remains once per installation/app type. Upgrading old deduplication markers
can cause one additional IAP/attribution event; backend upserts remain required.

An install without a Fire ID sends `device_id_hash: "unattributed"`, the same
value for every such device. An Amazon Kids child profile is the usual case:
Fire OS reports its advertising ID as all zeros. Events built in such a session
carry two more fields, right before `sdk_version`:

```json
{"event_name":"cp_click","event_id":"9a8b7c6d5e4f40312a1b0c9d8e7f6a5b","paid_app_id":"com.example.paid","donor_app_id":"com.example.donor","device_id_hash":"unattributed","placement":"banner","child_profile":true,"install_id":"5e0c2a4f9b7d4c1e8a3f6b2d9c0e1f47","sdk_version":"1.0.16","app_version":"2.7.9","ts":1791480000000}
```

- `child_profile` is `true` only when the system read of the advertising ID
  succeeded and returned the all-zero ID. It is absent in every other case,
  including a missing ID and a failed read.
- `install_id` is 32 lowercase hex characters, random, created on the first
  launch without a Fire ID and kept in PlayerPrefs (`amzn_install_id`). It is
  present whenever the Fire ID is confirmed missing, child profile or not. It
  is not derived from the device or the account, differs between apps on the
  same device, and is replaced when the app data is cleared or the app is
  reinstalled.

`device_id_hash` stays `unattributed`: `install_id` counts installs inside one
app and cannot link a click in one app to a first open in another. Events from
a device with a Fire ID carry neither field. An event left in the queue by an
earlier process goes as it was built: one queued by an older SDK version, or an
early click whose process exited before the Fire ID check finished, has neither
field. `first_open` is not sent again, so an install that reported it
before the update has no `install_id` on that event. `iap_link` and
`attribution` are still not sent without a Fire ID.

The backend ignores both fields until they are added to its allowlist of
top-level fields (see "Backend banner batching and version fields"): a boolean
and a 32-character value do not pass the current "short version-like" rule, and
the allowlist is applied to clicks and first opens only.

### Offline pause integration

`InternetConnection` restores time only when it changed a nonzero
`Time.timeScale` to zero. An existing game pause is left to the game, and a
new nonzero time scale set while offline is preserved on reconnection.

If several game systems own pause state, set `PauseGameWhenOffline` to false
and connect the module's `OnInternetLost` / `OnInternetAvailable` events to
the game's pause controller. Direct writes of zero by multiple owners are
indistinguishable; the SDK cannot infer another pause from an unchanged value.

### Build-time notes

The current dependency upgrade retains Unity 2022.3 and supports Android API
24. Enabled module dependencies and Android build tools are prepared
automatically. See [Android dependencies](ANDROID-DEPENDENCIES.md) for pinned
versions, installation behavior and verification limits.

- **Analytics App Type is reset on every Unity Editor start** (so a paid build
  cannot silently inherit yesterday's free type). Re-select it in
  `AMZN GoD > SDK Settings` before building — otherwise the build stops with a
  clear error message.
- Enabled IAP subscriptions must have `Term (days)` set, or the build stops.
- A set Console ID must be well-formed, entered for the bundle being built and
  match App Type; with Adjust enabled, the key must be a 12-character app token
  and a release build must not use Sandbox (see [Console ID and first_open
  fields](#console-id-and-first_open-fields)).
- With Cross-Promo disabled, IL2CPP builds may log a harmless warning about
  the `AMZNGoDSDK.Module.CrossPromo` assembly referenced from the package
  `link.xml`.

### One-click debug APK build

`AMZN GoD > SDK Settings` → **Сохранить и собрать APK** (save and build APK) runs the whole build checklist:

1. Project checks: not in Play Mode, no compile errors, Android Build Support
   installed, SDK config present, at least one enabled scene in Build Settings.
2. Analytics App Type: asked in a dialog when it is not set.
3. Active platform switched to Android (assets are reimported once).
4. Module dependencies, Android build tools and EDM Force Resolve — the same
   pass as **Проверить / повторить установку зависимостей**.
5. The checks of the SDK build hooks (App Type, Console ID and Adjust, IAP
   terms, Android toolchain, target API, AdMob App ID, disabled-module
   artifacts), reported as one list.
6. `BuildPipeline.BuildPlayer` into
   `Builds/Android/<product>_<version>_<time>.apk`.

The APK is always signed with Unity's debug keystore and is meant for testing,
not for store upload. The project's keystore, App Bundle and Export Project
settings are restored after the build. Progress and the result are shown in
the same section and survive domain reloads; **Отменить** (cancel) stops the checklist
between steps (a running package installation or Gradle build is not
interrupted).

CI (run **without** `-quit`; the editor exits with code 0 on success, 1 on
failure):

```
Unity.exe -batchmode -nographics -projectPath <project> -buildTarget Android ^
  -executeMethod AMZNGoDSDK.Editor.OneClickAndroidBuildCli.Run ^
  -amznAppType Free [-amznOutput Builds/Android/game.apk] [-amznDevelopment] ^
  -logFile build.log
```

`-amznAppType` (`Free` or `Paid`) is required when the Analytics module is
enabled, because App Type is reset on every editor start.

## Verified configurations

Android gradle exports from a clean Unity 2022.3.60f1 consumer project with
the package installed from the `Releases` branch and EDM4U 1.2.187 (verified
2026-08-23):

| Configuration | Result |
|---|---|
| All modules ON except Firebase | Export OK: IAP jars/.so, UniWebView.aar, ExoPlayer bridge sources, AppMetrica Java bridge, IngameDebugConsole.aar present; IAP receivers + bootstrap provider injected into the manifest; EDM file lists adjust / installreferrer / appmetrica / exoplayer |
| IAP OFF (rest ON) | Export OK: 9 IAP natives excluded, no Amazon IAP manifest entries |
| Cross-Promo OFF (rest ON) | Export OK: 7 CP natives excluded (incl. the module's AndroidManifest.xml), no CP manifest entries, no exoplayer in EDM file |
| All modules OFF | Export OK: only `unity-classes.jar`, EDM file removed, manifest clean |
| Firebase ON without Firebase SDK | Define skipped with a console warning (project keeps compiling); forcing the define fails compilation with CS0246 as designed |

The all-off transition was additionally rechecked on 2026-09-04 after the
prefab isolation change: clean import and post-toggle domain reload complete
without `Scripted Object has unknown format`, prefab-layout or missing-script
errors; no optional module assemblies or generated module resources remain.

The runtime IAP purchase flow on a real Amazon device is **not** covered by
these checks and must be verified on hardware.

## Migration from the .unitypackage distribution

See `Documentation~/MIGRATION.md` for the full guide (RU + EN). Short version:

1. Save your configuration file `Assets/Resources/amzn_god_sdk.json`
   (it lives outside the SDK folder and is normally not affected).
2. Delete the folder `Assets/AMZNGoDSDK` **together with its `.meta` files**
   (delete it from within Unity, or remove the folder and `AMZNGoDSDK.meta`).
3. Add the package via the git URL above.
4. Asset GUIDs are preserved, so existing scene/prefab references to SDK
   scripts and the SDK prefab keep working.
5. If your own asmdef referenced `AMZNGoD.Runtime` to reach
   `AmznGoDSDKCore`, add a reference to `AMZNGoDSDK.Core` (the facade moved to
   its own assembly).
6. Re-open `AMZN GoD > SDK Settings` and press Save once to re-apply defines
   and regenerate the EDM dependency file.

A detailed integration guide is maintained in the project documentation
(see `documentationUrl` in `package.json`).
