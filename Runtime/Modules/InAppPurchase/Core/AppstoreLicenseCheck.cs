#if AMZN_IAP_ENABLED
namespace AMZNGoDSDK.Runtime
{
    /// <summary>
    /// When to ask Amazon for the license, and how long to wait for the answer. The Appstore
    /// SDK reports its mode (SANDBOX / PRODUCTION) only after VerifyLicense has answered, so
    /// the mode is read on the answer rather than right after the service starts.
    ///
    /// One answer per game launch is enough: once it has come, a restart of the purchase
    /// service does not ask again. A request that timed out or failed may be repeated by the
    /// next restart. Nothing waits on this: purchases go on whatever the license says.
    /// </summary>
    internal sealed class AppstoreLicenseCheck
    {
        private readonly float _timeoutSeconds;
        private bool _waiting;
        private float _startedRealtime;

        public AppstoreLicenseCheck(float timeoutSeconds)
        {
            _timeoutSeconds = timeoutSeconds;
        }

        /// <summary>An answer has come at least once since the game started.</summary>
        public bool Answered { get; private set; }

        public bool IsWaiting => _waiting;

        /// <summary>True when the request should be sent now.</summary>
        public bool TryBegin(float realtime)
        {
            if (Answered || _waiting)
                return false;

            _waiting = true;
            _startedRealtime = realtime;
            return true;
        }

        /// <summary>The answer arrived, in time or after the wait was given up.</summary>
        public void Complete()
        {
            Answered = true;
            _waiting = false;
        }

        /// <summary>The request could not be sent at all.</summary>
        public void Fail() => _waiting = false;

        /// <summary>True once, when the wait runs out.</summary>
        public bool TryTimeout(float realtime)
        {
            if (!_waiting || realtime - _startedRealtime < _timeoutSeconds)
                return false;

            _waiting = false;
            return true;
        }
    }
}
#endif
