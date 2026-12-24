#if AMZN_FIREBASE_ENABLED
using System;
using UnityEngine;

namespace AMZNGoDSDK.Runtime
{
    public partial class FirebaseModule
    {
        private string _monetizationRemoteConfigKey = FirebaseSettingData.DefaultMonetizationRemoteConfigKey;
        private string MonetizationCacheKey => "amzn_sdk." + _monetizationRemoteConfigKey;

        /// <summary>
        /// The ads/subscriptions decision of this launch. Raised once, when Remote Config is resolved
        /// (fetched, failed or timed out). Core forwards it to <see cref="SdkMonetization"/>.
        /// </summary>
        public event Action<bool> OnMonetizationResolved;

        /// <summary>Decision of the previous launch; null when there has not been one yet.</summary>
        public bool? LastMonetizationDecision
        {
            get
            {
                int stored = PlayerPrefs.GetInt(MonetizationCacheKey, -1);
                return stored < 0 ? (bool?)null : stored != 0;
            }
        }

        /// <summary>Upper bound for a startup decision: the fetch timeout plus setup and activation.</summary>
        public float StartupDecisionTimeoutSeconds => _remoteConfigFetchTimeoutSeconds + 5f;

        private void ResolveMonetization()
        {
            if (!IsRemoteConfigConfigured) return;

            _remoteGroups.TryGetValue(_monetizationRemoteConfigKey, out string value);
            bool enabled = DecideMonetization(value, LastRemoteConfigFetchSucceeded, LastMonetizationDecision);
            if (!string.IsNullOrWhiteSpace(value) && !FirebaseSettingData.TryParseRemoteFlag(value, out _))
                Debug.LogWarning($"[FirebaseModule] '{value}' is not a valid value of {_monetizationRemoteConfigKey}; use true or false.");

            PlayerPrefs.SetInt(MonetizationCacheKey, enabled ? 1 : 0);
            PlayerPrefs.Save();
            Debug.Log($"[FirebaseModule] {_monetizationRemoteConfigKey} = {(enabled ? "true" : "false")} for this session.");
            OnMonetizationResolved?.Invoke(enabled);
        }

        /// <summary>
        /// A readable remote value wins. Without one, a successful fetch means the parameter is not
        /// set in the console (enabled), and a failed fetch keeps the decision of the previous launch.
        /// Internal for EditMode tests.
        /// </summary>
        internal static bool DecideMonetization(string remoteValue, bool fetchSucceeded, bool? lastDecision)
        {
            if (FirebaseSettingData.TryParseRemoteFlag(remoteValue, out bool enabled)) return enabled;
            return fetchSucceeded || (lastDecision ?? true);
        }
    }
}
#endif
