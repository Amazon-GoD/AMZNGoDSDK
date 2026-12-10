using System;
using System.Collections.Generic;

namespace AMZNGoDSDK.Editor
{
    // Зеркало Runtime-модели. Типы намеренно раздельные (см. SdkSettingsManager-конвертеры):
    // поле, добавленное только в одну модель, молча теряется при сохранении — любые правки
    // делать в ОБЕИХ моделях и ОБОИХ конвертерах одним коммитом.
    //
    // Награды из настроек убраны (ТЗ IAP-13): SDK ничего не начисляет — он сообщает события
    // и состояние, начисляет игра.

    [Serializable]
    public class InAppPurchaseSettingData : ModuleSettingData
    {
        public List<SubscriptionProduct> SubscriptionProducts = new();
        public List<ConsumableProduct> ConsumableProducts = new();
        public List<NonConsumableProduct> NonConsumableProducts = new();

        /// <summary>Seconds until the subscription banner's close button appears; 0 = immediately.</summary>
        public float SubscriptionBannerCloseButtonDelay =
            Runtime.InAppPurchaseSettingData.DefaultSubscriptionBannerCloseButtonDelay;
    }

    [Serializable]
    public class SubscriptionProduct
    {
        public string ProductId;
        public string DisplayName;

        /// <summary>Срок оплаченного периода в днях. 0 = «не задано» — Save Settings и билд остановятся (IAP-15).</summary>
        public int TermDays = 0;

        /// <summary>ТЕСТОВЫЙ срок в минутах: при > 0 заменяет TermDays в расчёте периодов.
        /// Для проверки продлений реальным временем; в прод-конфиге обязан быть 0.</summary>
        public int TestTermMinutes = 0;

        public bool Enabled = true;

        /// <summary>Id мини-игры хаба. Непустой — подписка продаёт доступ к мини-игре. Пусто — обычная подписка.</summary>
        public string MiniGameId;

        /// <summary>Базовая цена периода в консоли Amazon, USD; 0 = не задано. Только для мини-игр.</summary>
        public float PriceUsd;

        /// <summary>Term SKU подписки из консоли Amazon: по нему Amazon отдаёт строку цены. Пусто — цена по Product ID.</summary>
        public string TermSku;

        /// <summary>
        /// Плейсменты баннера подписки (ShowSubBanner), первый — по умолчанию. В JSON-конфиг не
        /// попадают: ссылки на спрайты хранит ассет SubscriptionBannerSettings, его пишет и читает
        /// SubscriptionBannerSettingsStore. Поэтому и тип общий с рантаймом — зеркалить нечего.
        /// </summary>
        public List<Runtime.SubscriptionBannerPlacement> BannerPlacements = new();
    }

    [Serializable]
    public class ConsumableProduct
    {
        public string ProductId;
        public string DisplayName;
        public bool Enabled = true;
    }

    /// <summary>Разовая покупка (ENTITLED): право выдаётся один раз и не теряется, кроме возврата денег (IAP-05).</summary>
    [Serializable]
    public class NonConsumableProduct
    {
        public string ProductId;
        public string DisplayName;
        public bool Enabled = true;

        /// <summary>Id мини-игры хаба (^[a-z0-9_]{1,40}$, уникальный); пусто — обычный товар.</summary>
        public string MiniGameId;

        /// <summary>Базовая цена товара в консоли Amazon, USD; 0 = не задано. Цену не назначает.</summary>
        public float PriceUsd;
    }
}
