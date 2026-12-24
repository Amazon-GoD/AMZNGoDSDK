using NUnit.Framework;

namespace AMZNGoDSDK.Runtime.Tests
{
    /// <summary>
    /// FirebaseModule.DecideMonetization: a readable remote value wins; without one a successful fetch
    /// means "not configured" (enabled), a failed fetch keeps the decision of the previous launch.
    /// </summary>
    public class FirebaseMonetizationTests
    {
        [TestCase("false", true, null, false, TestName = "Decide_RemoteFalse")]
        [TestCase("true", true, false, true, TestName = "Decide_RemoteTrue_OverridesLastDecision")]
        [TestCase("false", false, true, false, TestName = "Decide_FetchFailed_ActivatedValueStillWins")]
        [TestCase(null, true, false, true, TestName = "Decide_ParameterRemoved_Enabled")]
        [TestCase("", true, false, true, TestName = "Decide_EmptyValue_Enabled")]
        [TestCase("maybe", true, false, true, TestName = "Decide_UnreadableValue_Enabled")]
        [TestCase(null, false, false, false, TestName = "Decide_FetchFailed_KeepsDisabled")]
        [TestCase(null, false, true, true, TestName = "Decide_FetchFailed_KeepsEnabled")]
        [TestCase(null, false, null, true, TestName = "Decide_FirstLaunchOffline_Enabled")]
        public void DecideMonetization_Cases(string remote, bool fetchSucceeded, object last, bool expected)
        {
            Assert.AreEqual(expected, FirebaseModule.DecideMonetization(remote, fetchSucceeded, (bool?)last));
        }
    }
}
