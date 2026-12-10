#if AMZN_IAP_ENABLED
using System.Collections.Generic;
using com.amazon.device.iap.cpt;
using UnityEngine;

namespace AMZNGoDSDK.Runtime
{
    internal enum IapProductKind
    {
        Subscription,
        Consumable,
        NonConsumable,
    }

    internal sealed class IapConfiguredProduct
    {
        public string ProductId;
        public IapProductKind Kind;
        public bool Enabled;
        public int TermDays;          // только для подписок; 0 = не задан (IAP-15)
        public int TestTermMinutes;   // ТЕСТ: > 0 заменяет TermDays в расчёте периодов
        public string DisplayName;
        public string MiniGameId;     // NonConsumable или Subscription; null = обычный товар, не мини-игра хаба
        public float PriceUsd;        // базовая цена из настроек (мини-игры); 0 = не задано
        public string TermSku;        // только для подписок: SKU, по которому Amazon отдаёт цену; null = не задан

        public bool IsMiniGame => !string.IsNullOrEmpty(MiniGameId);

        /// <summary>Срок периода в днях для калькулятора: тестовый срок в минутах (если
        /// задан) выражается дробными днями — математика периодов и так на double.</summary>
        public double EffectiveTermDays =>
            TestTermMinutes > 0 ? TestTermMinutes / 1440.0 : TermDays;
    }

    /// <summary>
    /// Каталог настроенных продуктов. Держит два множества с РАЗНЫМИ ролями — их слипание
    /// в одном registeredProductIds и было сутью IAP-04:
    ///  • известные SKU (_bySku) — для матчинга чеков, независимо от Enabled (IAP-08:
    ///    выключение товара не должно отбирать доступ у заплативших);
    ///  • список к запросу каталога (_catalogRequestSkus) — наполняется заново при КАЖДОМ
    ///    Configure, поэтому RetryInitialize реально перезапрашивает цены.
    /// Enabled читается ровно в одном месте — CanBuy.
    /// </summary>
    internal sealed class IapProductCatalog
    {
        private readonly Dictionary<string, IapConfiguredProduct> _bySku = new();
        private readonly List<string> _catalogRequestSkus = new();
        private readonly HashSet<string> _longLivedSkus = new();
        private readonly Dictionary<string, ProductData> _productDataCache = new();
        private readonly List<IapMiniGameProduct> _miniGames = new();
        private readonly HashSet<string> _miniGameIds = new();
        private readonly Dictionary<string, IapConfiguredProduct> _byTermSku = new();

        /// <summary>Configure уже вызывался с настройками: каталог мини-игр можно читать.</summary>
        public bool IsConfigured { get; private set; }

        /// <summary>Мини-игры хаба — подписки и разовые покупки с непустым MiniGameId, в порядке настроек.
        /// Каталог из сборки: доступен без сети и до ответа стора.</summary>
        public IReadOnlyList<IapMiniGameProduct> MiniGameProducts => _miniGames;

        /// <summary>Подписки и разовые покупки — права, выражаемые снапшотом сверки.</summary>
        public ISet<string> LongLivedSkus => _longLivedSkus;

        public IReadOnlyList<string> CatalogRequestSkus => _catalogRequestSkus;

        public void Configure(InAppPurchaseSettingData settings)
        {
            _bySku.Clear();
            _catalogRequestSkus.Clear();
            _longLivedSkus.Clear();
            _miniGames.Clear();
            _miniGameIds.Clear();
            _byTermSku.Clear();
            IsConfigured = false;

            if (settings == null)
                return;

            IsConfigured = true;

            if (settings.SubscriptionProducts != null)
                foreach (var p in settings.SubscriptionProducts)
                    if (p != null)
                        Register(p.ProductId, IapProductKind.Subscription, p.Enabled, p.TermDays, p.TestTermMinutes,
                            p.DisplayName, p.MiniGameId, p.PriceUsd, p.TermSku);

            if (settings.ConsumableProducts != null)
                foreach (var p in settings.ConsumableProducts)
                    if (p != null)
                        Register(p.ProductId, IapProductKind.Consumable, p.Enabled, 0, 0);

            if (settings.NonConsumableProducts != null)
                foreach (var p in settings.NonConsumableProducts)
                    if (p != null)
                        Register(p.ProductId, IapProductKind.NonConsumable, p.Enabled, 0, 0,
                            p.DisplayName, p.MiniGameId, p.PriceUsd);
        }

        private void Register(string sku, IapProductKind kind, bool enabled, int termDays, int testTermMinutes,
            string displayName = null, string miniGameId = null, float priceUsd = 0f, string termSku = null)
        {
            if (string.IsNullOrWhiteSpace(sku))
                return;

            sku = sku.Trim();
            miniGameId = string.IsNullOrWhiteSpace(miniGameId) ? null : miniGameId.Trim();
            termSku = string.IsNullOrWhiteSpace(termSku) ? null : termSku.Trim();

            if (termSku == sku)
                termSku = null;

            if (_bySku.ContainsKey(sku))
            {
                // Дубликаты режутся ещё валидацией окна настроек; здесь только страховка.
                Debug.LogWarning($"[AMZNGoDSDK] Duplicate product id in settings: {sku}");
                return;
            }

            // Громко и при каждом Configure: тестовый срок в прод-конфиге означает периоды
            // каждые несколько минут у реальных игроков.
            if (testTermMinutes > 0)
                Debug.LogWarning($"[AMZNGoDSDK] TEST term active for '{sku}': {testTermMinutes} min instead of " +
                                 $"{termDays} d. Must be 0 in a production config (SDK Settings → Term minutes (TEST)).");

            // Повтор MiniGameId режет валидация окна настроек; здесь страховка: второй товар
            // с тем же id остаётся обычным товаром своего типа, в хаб не попадает.
            if (miniGameId != null && !_miniGameIds.Add(miniGameId))
            {
                Debug.LogWarning($"[AMZNGoDSDK] Duplicate MiniGameId in settings: {miniGameId} (product {sku})");
                miniGameId = null;
            }

            if (float.IsNaN(priceUsd) || float.IsInfinity(priceUsd) || priceUsd < 0f)
                priceUsd = 0f;

            // Term SKU, совпавший с чужим товаром или чужим term SKU, ничей: цену по нему
            // не угадываем. Проверка порядка не знает, поэтому чужой ProductId, объявленный
            // ниже, отсекается ещё и при чтении цены (GetPriceDisplay).
            if (termSku != null && (_bySku.ContainsKey(termSku) || _byTermSku.ContainsKey(termSku)))
            {
                Debug.LogWarning($"[AMZNGoDSDK] Term SKU '{termSku}' of '{sku}' repeats another product; ignored.");
                termSku = null;
            }

            var configured = new IapConfiguredProduct
            {
                ProductId = sku,
                Kind = kind,
                Enabled = enabled,
                TermDays = termDays,
                TestTermMinutes = testTermMinutes,
                DisplayName = displayName,
                MiniGameId = miniGameId,
                PriceUsd = miniGameId != null ? priceUsd : 0f,
                TermSku = termSku,
            };

            _bySku[sku] = configured;

            if (termSku != null)
                _byTermSku[termSku] = configured;

            if (miniGameId != null)
                _miniGames.Add(new IapMiniGameProduct(miniGameId, sku, displayName, enabled, priceUsd,
                    kind == IapProductKind.Subscription));

            if (kind != IapProductKind.Consumable)
                _longLivedSkus.Add(sku);

            // Цены нужны только тому, что продаётся; выключенный товар не запрашиваем.
            if (enabled)
            {
                if (!_catalogRequestSkus.Contains(sku))
                    _catalogRequestSkus.Add(sku);

                if (termSku != null && !_catalogRequestSkus.Contains(termSku))
                    _catalogRequestSkus.Add(termSku);
            }
        }

        public bool TryResolve(string sku, out IapConfiguredProduct product)
        {
            product = null;
            return !string.IsNullOrEmpty(sku) && _bySku.TryGetValue(sku, out product);
        }

        /// <summary>
        /// Матчинг ЧЕКА к настроенному продукту (раздел H ТЗ). Основной путь — точный
        /// receipt.Sku; фолбэки закрывают подписочный квирк Amazon, когда чек приходит с
        /// term SKU вместо родительского:
        ///  1) receipt.TermSku совпал с настроенным SKU (в настройках завели term);
        ///  2) receipt.Sku — term вида «родительский + суффикс», и родительский-префикс
        ///     ровно один среди настроенных подписок (неоднозначность = не угадываем).
        /// Нормализацию Sku к настроенному ProductId делает вызывающий.
        /// </summary>
        public bool TryResolveReceipt(PurchaseReceipt receipt, out IapConfiguredProduct product)
        {
            product = null;
            if (receipt == null)
                return false;

            if (TryResolve(receipt.Sku, out product))
                return true;

            if (TryResolve(receipt.TermSku, out product))
                return true;

            // Term SKU, заведённый в настройках рядом с родительским.
            if (TryResolveTerm(receipt.Sku, out product) || TryResolveTerm(receipt.TermSku, out product))
                return true;

            if (receipt.ProductType == "SUBSCRIPTION" && !string.IsNullOrEmpty(receipt.Sku))
            {
                IapConfiguredProduct match = null;
                foreach (var candidate in _bySku.Values)
                {
                    if (candidate.Kind != IapProductKind.Subscription)
                        continue;
                    if (receipt.Sku.Length <= candidate.ProductId.Length
                        || !receipt.Sku.StartsWith(candidate.ProductId, System.StringComparison.Ordinal))
                        continue;

                    if (match != null)
                        return false;   // два префикса-кандидата — неоднозначно
                    match = candidate;
                }

                if (match != null)
                {
                    product = match;
                    return true;
                }
            }

            return false;
        }

        /// <summary>SKU — мини-игра хаба (товар с MiniGameId), независимо от Enabled.</summary>
        public bool IsMiniGameSku(string sku) => TryResolve(sku, out var product) && product.IsMiniGame;

        /// <summary>MiniGameId по SKU или null, если SKU — не мини-игра.</summary>
        public string GetMiniGameId(string sku) =>
            TryResolve(sku, out var product) && product.IsMiniGame ? product.MiniGameId : null;

        /// <summary>Единственное место, где Enabled влияет на поведение (IAP-08).</summary>
        public bool CanBuy(string sku) => TryResolve(sku, out var product) && product.Enabled;

        public void StoreProductData(Dictionary<string, ProductData> map)
        {
            foreach (var kvp in map)
                _productDataCache[kvp.Key] = kvp.Value;
        }

        public ProductData GetProduct(string sku)
        {
            if (string.IsNullOrEmpty(sku))
                return null;
            _productDataCache.TryGetValue(sku, out var data);
            return data;
        }

        private bool TryResolveTerm(string termSku, out IapConfiguredProduct product)
        {
            product = null;
            return !string.IsNullOrEmpty(termSku)
                   && _byTermSku.TryGetValue(termSku, out product)
                   && !_bySku.ContainsKey(termSku);
        }

        /// <summary>
        /// Строка цены, как её прислал Amazon. У подписки Amazon отдаёт цену по term SKU, а
        /// товар в настройках и в событиях — родительский, поэтому сначала смотрим term SKU
        /// и только потом сам товар. Null, пока стор цену не прислал.
        /// </summary>
        public string GetPriceDisplay(string sku)
        {
            if (TryResolve(sku, out var product) && product.TermSku != null && !_bySku.ContainsKey(product.TermSku))
            {
                string termPrice = GetProduct(product.TermSku)?.Price;

                if (!string.IsNullOrEmpty(termPrice))
                    return termPrice;
            }

            return GetProduct(sku)?.Price;
        }

        public IEnumerable<ProductData> GetAllProducts() => _productDataCache.Values;

        public int CachedProductCount => _productDataCache.Count;
    }
}
#endif
