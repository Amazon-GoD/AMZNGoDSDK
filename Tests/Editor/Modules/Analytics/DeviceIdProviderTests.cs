using NUnit.Framework;

namespace AMZNGoDSDK.Runtime.Tests
{
    /// <summary>
    /// Pure parts of DeviceIdProvider: SHA-256 hashing of the Fire ID and the usable-ID check.
    /// Nothing here touches PlayerPrefs or the resolve flow.
    /// </summary>
    public class DeviceIdProviderTests
    {
        private const string ZeroFireId = "00000000-0000-0000-0000-000000000000";

        // SHA-256("abc") and SHA-256("") from FIPS 180-2 test vectors.
        private const string Sha256Abc = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

        [Test]
        public void HashDeviceId_KnownValue_MatchesSha256Vector()
        {
            Assert.AreEqual(Sha256Abc, DeviceIdProvider.HashDeviceId("abc"));
        }

        [Test]
        public void HashDeviceId_IsTrimmedAndCaseInsensitive()
        {
            Assert.AreEqual(Sha256Abc, DeviceIdProvider.HashDeviceId("ABC"));
            Assert.AreEqual(Sha256Abc, DeviceIdProvider.HashDeviceId("  abc \n"));
            Assert.AreEqual(Sha256Abc, DeviceIdProvider.HashDeviceId("\tAbC"));
        }

        [Test]
        public void HashDeviceId_IsStableLowercaseHex64()
        {
            string first = DeviceIdProvider.HashDeviceId("0a1b2c3d-4e5f-6789-abcd-ef0123456789");
            string second = DeviceIdProvider.HashDeviceId("0a1b2c3d-4e5f-6789-abcd-ef0123456789");

            Assert.AreEqual(first, second);
            Assert.AreEqual(64, first.Length);
            Assert.AreEqual(first.ToLowerInvariant(), first);
            Assert.IsFalse(first.Contains("-"));
        }

        [Test]
        public void HashDeviceId_DifferentIds_ProduceDifferentHashes()
        {
            Assert.AreNotEqual(DeviceIdProvider.HashDeviceId("id-one"), DeviceIdProvider.HashDeviceId("id-two"));
        }

        [Test]
        public void HashDeviceId_NullOrEmpty_ReturnsNull()
        {
            Assert.IsNull(DeviceIdProvider.HashDeviceId(null));
            Assert.IsNull(DeviceIdProvider.HashDeviceId(string.Empty));
        }

        // Regression 1.0.8: an all-zero Fire ID (child profile) and empty values must not count as an identity.
        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase("\n")]
        [TestCase("00000000-0000-0000-0000-000000000000")]
        [TestCase("  00000000-0000-0000-0000-000000000000  ")]
        public void IsUsableId_RejectsEmptyAndZeroFireId(string rawId)
        {
            Assert.IsFalse(DeviceIdProvider.IsUsableId(rawId));
        }

        [TestCase("0a1b2c3d-4e5f-6789-abcd-ef0123456789")]
        [TestCase("  0a1b2c3d-4e5f-6789-abcd-ef0123456789 ")]
        [TestCase("00000000-0000-0000-0000-000000000001")]
        public void IsUsableId_AcceptsRealIds(string rawId)
        {
            Assert.IsTrue(DeviceIdProvider.IsUsableId(rawId));
        }

        [Test]
        public void IsUsableId_ZeroFireIdConstant_IsRejected()
        {
            Assert.IsFalse(DeviceIdProvider.IsUsableId(ZeroFireId));
        }

        // Amazon's documentation gives the child-profile ID with 11 zeros in the last group, devices
        // report 12: neither form is a device identity, and both mean a child profile.
        [TestCase("00000000-0000-0000-0000-000000000000")]
        [TestCase("00000000-0000-0000-0000-00000000000")]
        [TestCase("  00000000-0000-0000-0000-000000000000 \n")]
        [TestCase("00000000000000000000000000000000")]
        [TestCase("0")]
        public void IsZeroId_ZerosAndDashesOnly_IsZero(string rawId)
        {
            Assert.IsTrue(DeviceIdProvider.IsZeroId(rawId));
            Assert.IsFalse(DeviceIdProvider.IsUsableId(rawId));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase("-")]
        [TestCase("----")]
        [TestCase("00000000-0000-0000-0000-000000000001")]
        [TestCase("0a1b2c3d-4e5f-6789-abcd-ef0123456789")]
        [TestCase("0000 0000")]
        public void IsZeroId_AnythingElse_IsNotZero(string rawId)
        {
            Assert.IsFalse(DeviceIdProvider.IsZeroId(rawId));
        }

        // The install ID is Guid "N": exactly 32 lowercase hex characters. Anything else read back
        // from storage is replaced, and anything else is never put into an event.
        [TestCase("5e0c2a4f9b7d4c1e8a3f6b2d9c0e1f47")]
        [TestCase("00000000000000000000000000000000")]
        [TestCase("ffffffffffffffffffffffffffffffff")]
        public void IsValidInstallId_AcceptsGuidN(string value)
        {
            Assert.IsTrue(DeviceIdProvider.IsValidInstallId(value));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("5e0c2a4f9b7d4c1e8a3f6b2d9c0e1f4")]
        [TestCase("5e0c2a4f9b7d4c1e8a3f6b2d9c0e1f470")]
        [TestCase("5E0C2A4F9B7D4C1E8A3F6B2D9C0E1F47")]
        [TestCase("5e0c2a4f-9b7d-4c1e-8a3f-6b2d9c0e1f47")]
        [TestCase("5e0c2a4f9b7d4c1e8a3f6b2d9c0e1g47")]
        [TestCase(" 5e0c2a4f9b7d4c1e8a3f6b2d9c0e1f4")]
        public void IsValidInstallId_RejectsEverythingElse(string value)
        {
            Assert.IsFalse(DeviceIdProvider.IsValidInstallId(value));
        }

        [Test]
        public void IsValidInstallId_NewGuidN_IsValid()
        {
            Assert.IsTrue(DeviceIdProvider.IsValidInstallId(System.Guid.NewGuid().ToString("N")));
        }
    }
}
