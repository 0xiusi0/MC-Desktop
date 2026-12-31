// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;

namespace MCDesktop
{
    /// <summary>
    /// 容器 UI 的统一 tooltip 入口：物品栏（以及未来箱子/展示框等）hover 到槽位时调用 ShowItem，
    /// 移出或拖拽时调用 Hide。不引入额外触发接口。
    /// </summary>
    public sealed class TooltipService : IDisposable
    {
        private readonly LangManager _lang;
        private readonly ItemTooltipResolver _resolver;
        private readonly TooltipForm _form;
        private bool _disposed;

        public TooltipService(LangManager lang, Func<string, Bitmap> textureLoader,
            Func<string, byte[]> fontDataLoader, float uiScale)
        {
            _lang = lang ?? new LangManager();
            _resolver = new ItemTooltipResolver(_lang);
            _form = new TooltipForm();
            _form.SetUiScale(uiScale);
            _form.SetResourceLoaders(textureLoader, fontDataLoader);
        }

        public LangManager Language => _lang;

        public bool IsShowing => !_disposed && _form.IsShowing;

        public IntPtr VisibleHandle => _disposed ? IntPtr.Zero : _form.VisibleHandle;

        public void SetUiScale(float scale)
        {
            if (_disposed)
                return;
            _form.SetUiScale(scale);
        }

        public void RefreshMaterials()
        {
            if (_disposed)
                return;
            _form.RefreshMaterials();
        }

        public void SetCreativeTabs(IEnumerable<InventoryTab> tabs)
        {
            if (_disposed)
                return;
            _resolver.SetCreativeTabs(tabs);
        }

        public bool TryGetDisplayNames(string type, string id,
            out string currentName, out string englishName)
        {
            currentName = null;
            englishName = null;
            if (_disposed)
                return false;
            return _resolver.TryGetDisplayNames(type, id, out currentName, out englishName);
        }

        public void ShowItem(string type, string id, Dictionary<string, string> state, Point mousePos)
        {
            if (_disposed)
                return;
            try
            {
                if (string.IsNullOrWhiteSpace(id) ||
                    string.Equals(type?.Trim(), "Empty", StringComparison.OrdinalIgnoreCase))
                {
                    _form.HideTooltip();
                    return;
                }
                TooltipContent content = _resolver.Resolve(type, id, state);
                if (content == null)
                {
                    _form.HideTooltip();
                    return;
                }
                _form.ShowTooltip(content, mousePos);
            }
            catch (Exception ex)
            {
                _form.HideTooltip();
                Logger.Info("Tooltip", $"ShowItem 失败 '{id}': {ex.Message}");
            }
        }

        public void ShowText(string text, Point mousePos)
        {
            if (_disposed)
                return;
            try
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    _form.HideTooltip();
                    return;
                }
                _form.ShowTooltip(new TooltipContent { Title = text }, mousePos);
            }
            catch (Exception ex)
            {
                _form.HideTooltip();
                Logger.Info("Tooltip", $"ShowText 失败: {ex.Message}");
            }
        }

        public void Hide()
        {
            if (_disposed)
                return;
            _form.HideTooltip();
        }

        public void EnsureTopMostAbove()
        {
            if (_disposed)
                return;
            _form.EnsureTopMostAbove();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _form.Dispose(); } catch (Exception) { }
        }
    }
}
