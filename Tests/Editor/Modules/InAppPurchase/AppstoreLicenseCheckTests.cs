#if AMZN_IAP_ENABLED
using NUnit.Framework;

namespace AMZNGoDSDK.Runtime.Tests
{
    public sealed class AppstoreLicenseCheckTests
    {
        [Test]
        public void Begin_AsksOnce_WhileWaiting()
        {
            var check = new AppstoreLicenseCheck(10f);

            Assert.IsTrue(check.TryBegin(0f));
            Assert.IsFalse(check.TryBegin(1f));
            Assert.IsTrue(check.IsWaiting);
        }

        [Test]
        public void Answer_StopsFurtherRequests_ForTheWholeLaunch()
        {
            var check = new AppstoreLicenseCheck(10f);
            check.TryBegin(0f);

            check.Complete();

            Assert.IsTrue(check.Answered);
            Assert.IsFalse(check.TryBegin(100f), "a service restart must not ask again");
            Assert.IsFalse(check.TryTimeout(100f));
        }

        [Test]
        public void Timeout_FiresOnce_AfterTenSeconds()
        {
            var check = new AppstoreLicenseCheck(10f);
            check.TryBegin(5f);

            Assert.IsFalse(check.TryTimeout(14.9f));
            Assert.IsTrue(check.TryTimeout(15f));
            Assert.IsFalse(check.TryTimeout(16f));
            Assert.IsFalse(check.Answered);
        }

        [Test]
        public void TimedOutOrFailedRequest_MayBeRepeated()
        {
            var check = new AppstoreLicenseCheck(10f);
            check.TryBegin(0f);
            check.TryTimeout(10f);
            Assert.IsTrue(check.TryBegin(20f));

            check.Fail();
            Assert.IsTrue(check.TryBegin(30f));
        }

        [Test]
        public void LateAnswer_AfterTimeout_StillCounts()
        {
            var check = new AppstoreLicenseCheck(10f);
            check.TryBegin(0f);
            check.TryTimeout(10f);

            check.Complete();

            Assert.IsTrue(check.Answered);
            Assert.IsFalse(check.TryBegin(20f));
        }
    }
}
#endif
