using NUnit.Framework;
using UnityEngine;
using AMZNGoDSDK.Runtime;

namespace AMZNGoDSDK.Editor.Tests
{
    /// <summary>
    /// <see cref="SubscriptionBannerProduct.FindFirstWithImage"/>. SDK Settings writes a "default"
    /// placement for every subscription, so the presence of placements does not mean there is
    /// anything to show: an image-less subscription used to take a turn of the rotation.
    /// </summary>
    public class SubscriptionBannerSettingsTests
    {
        private Texture2D _texture;
        private Sprite _sprite;

        [SetUp]
        public void SetUp()
        {
            _texture = new Texture2D(2, 2);
            _sprite = Sprite.Create(_texture, new Rect(0, 0, 2, 2), Vector2.zero);
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_sprite);
            Object.DestroyImmediate(_texture);
        }

        [Test]
        public void DefaultPlacementWithoutImages_HasNothingToShow()
        {
            var product = new SubscriptionBannerProduct { ProductId = "vip" };
            Assert.IsNull(product.FindFirstWithImage());

            product.Placements.Add(new SubscriptionBannerPlacement { Name = "default" });
            Assert.IsNull(product.FindFirstWithImage());

            product.Placements = null;
            Assert.IsNull(product.FindFirstWithImage());
        }

        [Test]
        public void ReturnsFirstPlacementWithAnyOrientation()
        {
            var vertical = new SubscriptionBannerPlacement { Name = "noads", Vertical = _sprite };
            var product = new SubscriptionBannerProduct { ProductId = "vip" };
            product.Placements.Add(new SubscriptionBannerPlacement { Name = "default" });
            product.Placements.Add(vertical);
            product.Placements.Add(new SubscriptionBannerPlacement { Name = "shop", Horizontal = _sprite });

            Assert.AreSame(vertical, product.FindFirstWithImage());
            Assert.AreSame(_sprite, vertical.GetBackground(horizontal: true));
        }
    }
}
