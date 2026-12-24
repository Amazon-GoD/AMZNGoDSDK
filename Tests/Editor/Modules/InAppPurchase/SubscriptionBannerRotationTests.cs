using NUnit.Framework;

namespace AMZNGoDSDK.Runtime.Tests
{
    /// <summary>
    /// SubscriptionBannerRotation: positions of the subscription banner circles, kept between launches.
    /// </summary>
    public class SubscriptionBannerRotationTests
    {
        [Test]
        public void UnknownKey_StartsFromFirst()
        {
            var rotation = new SubscriptionBannerRotation();

            Assert.AreEqual(0, rotation.GetNext("a", 3));
            Assert.AreEqual(0, rotation.GetNext("a", 0));
        }

        [Test]
        public void MarkShown_WalksTheCircle()
        {
            var rotation = new SubscriptionBannerRotation();

            rotation.MarkShown("a", 0);
            Assert.AreEqual(1, rotation.GetNext("a", 3));
            Assert.AreEqual(1, rotation.GetNext("a", 3), "Asking must not move the circle.");

            rotation.MarkShown("a", 2);
            Assert.AreEqual(0, rotation.GetNext("a", 3));
            Assert.AreEqual(0, rotation.GetNext("b", 3), "Circles are independent.");
        }

        // Before: the positions lived in memory, so one banner per launch was always the first one.
        [Test]
        public void Json_KeepsPositionsBetweenLaunches()
        {
            var rotation = new SubscriptionBannerRotation();
            rotation.MarkShown("set:*|", 0);
            rotation.MarkShown("sku:vip \"week\"", 1);

            var restored = SubscriptionBannerRotation.FromJson(rotation.ToJson());

            Assert.AreEqual(1, restored.GetNext("set:*|", 2));
            Assert.AreEqual(2, restored.GetNext("sku:vip \"week\"", 3));
        }

        [Test]
        public void CircleGotShorter_IndexStaysInRange()
        {
            var rotation = new SubscriptionBannerRotation();
            rotation.MarkShown("a", 4);

            Assert.AreEqual(1, rotation.GetNext("a", 2));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("{}")]
        [TestCase("not json")]
        [TestCase("{\"Entries\":[{\"Key\":\"\",\"Next\":2}]}")]
        public void BrokenStorage_StartsOver(string json)
        {
            Assert.AreEqual(0, SubscriptionBannerRotation.FromJson(json).Count);
        }

        [Test]
        public void NegativeStoredPosition_StartsFromFirst()
        {
            var rotation = SubscriptionBannerRotation.FromJson("{\"Entries\":[{\"Key\":\"a\",\"Next\":-5}]}");

            Assert.AreEqual(0, rotation.GetNext("a", 3));
        }

        [Test]
        public void OldestCirclesAreEvicted()
        {
            var rotation = new SubscriptionBannerRotation();
            rotation.MarkShown("old", 0);
            rotation.MarkShown("kept", 0);
            for (int i = 0; i < SubscriptionBannerRotation.MaxEntries - 2; i++)
                rotation.MarkShown("k" + i, 0);

            rotation.MarkShown("kept", 1);
            rotation.MarkShown("new", 0);

            Assert.AreEqual(SubscriptionBannerRotation.MaxEntries, rotation.Count);
            Assert.AreEqual(0, rotation.GetNext("old", 5));
            Assert.AreEqual(2, rotation.GetNext("kept", 5), "A recently used circle must survive.");
        }
    }
}
