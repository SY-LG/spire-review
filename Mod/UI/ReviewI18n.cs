using MegaCrit.Sts2.Core.Localization;

namespace SpireReview;

internal static class ReviewI18n
{
    internal static bool IsZh
    {
        get
        {
            try
            {
                string? lang = LocManager.Instance?.Language;
                return string.IsNullOrEmpty(lang) || lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return true;
            }
        }
    }

    internal static string T(string zh, string en) => IsZh ? zh : en;
}
