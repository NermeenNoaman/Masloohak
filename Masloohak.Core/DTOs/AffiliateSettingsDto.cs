namespace Masloohak.Core.DTOs
{
    public class AffiliateSettingsDto
    {
        public int StoreId { get; set; }
        public string StoreName { get; set; } = string.Empty;
        public string? AffiliateTemplate { get; set; }
        public string? AffiliateTag { get; set; }
    }

    public class UpdateAffiliateSettingsDto
    {
        public string? AffiliateTemplate { get; set; }
        public string? AffiliateTag { get; set; }
    }
}