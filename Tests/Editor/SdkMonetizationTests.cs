using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using AMZNGoDSDK.Runtime;

namespace AMZNGoDSDK.Editor.Tests
{
    /// <summary>
    /// <see cref="SdkMonetization"/>: the ads/subscriptions switch every ad and IAP module reads.
    /// </summary>
    public class SdkMonetizationTests
    {
        private readonly List<bool> _events = new List<bool>();

        [SetUp]
        public void SetUp()
        {
            SdkMonetization.Reset();
            _events.Clear();
            SdkMonetization.Changed += _events.Add;
        }

        [TearDown]
        public void TearDown() => SdkMonetization.Reset();

        [Test]
        public void Default_IsEnabled()
        {
            // Firebase or Remote Config off: nobody calls Begin, nothing may be blocked.
            AssertState(enabled: true, pending: false, disabled: false);
        }

        [Test]
        public void Begin_FirstLaunch_WaitsForDecision()
        {
            SdkMonetization.Begin(null);

            AssertState(enabled: false, pending: true, disabled: false);
        }

        [Test]
        public void Begin_AppliesDecisionOfPreviousLaunch()
        {
            SdkMonetization.Begin(false);
            AssertState(enabled: false, pending: false, disabled: true);

            SdkMonetization.Begin(true);
            AssertState(enabled: true, pending: false, disabled: false);
        }

        [Test]
        public void Changed_RaisedOnlyWhenEnabledFlips()
        {
            SdkMonetization.Begin(null);      // enabled -> pending
            SdkMonetization.Resolve(false);   // pending -> disabled: IsEnabled stays false
            SdkMonetization.Resolve(false);
            SdkMonetization.Resolve(true);
            SdkMonetization.Resolve(true);

            Assert.AreEqual(new[] { false, true }, _events);
        }

        [Test]
        public void Changed_ThrowingGameListener_DoesNotStopOthers()
        {
            SdkMonetization.Reset();
            SdkMonetization.Changed += _ => throw new InvalidOperationException("game code");
            SdkMonetization.Changed += _events.Add;
            LogAssert.Expect(LogType.Exception, new Regex("game code"));

            SdkMonetization.Resolve(false);

            Assert.AreEqual(new[] { false }, _events);
            Assert.IsTrue(SdkMonetization.IsDisabled);
        }

        private static void AssertState(bool enabled, bool pending, bool disabled)
        {
            Assert.AreEqual(enabled, SdkMonetization.IsEnabled, nameof(SdkMonetization.IsEnabled));
            Assert.AreEqual(pending, SdkMonetization.IsPending, nameof(SdkMonetization.IsPending));
            Assert.AreEqual(disabled, SdkMonetization.IsDisabled, nameof(SdkMonetization.IsDisabled));
        }
    }
}
