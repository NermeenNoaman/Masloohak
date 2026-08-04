using Masloohak.Core.DTOs;

namespace Masloohak.Core.Interfaces
{
    public interface IArticleService
    {
        Task<(IEnumerable<ArticleListDto> Articles, int TotalCount)> GetAdminArticlesAsync(string? search, string? sort, int page, int pageSize);
        Task<ArticleDto?> GetAdminArticleByIdAsync(int id);
        Task<ArticleDto> CreateArticleAsync(CreateArticleDto dto);
        Task<bool> UpdateArticleAsync(int id, UpdateArticleDto dto);
        Task<bool> SoftDeleteArticleAsync(int id);
        Task<ArticleDto?> GetPublicArticleBySlugAsync(string slug);
        Task<IEnumerable<ArticleListDto>> GetPublicArticlesAsync();
    }
}