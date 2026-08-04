using Masloohak.Core.Entities;

namespace Masloohak.Core.Interfaces
{
    public interface IArticleRepository
    {
        Task<IEnumerable<Article>> GetAllAdminAsync(string? search, string? sort, int page, int pageSize);
        Task<int> GetCountAdminAsync(string? search);
        Task<Article?> GetByIdAsync(int id);
        Task<Article?> GetBySlugAsync(string slug);
        Task<bool> SlugExistsAsync(string slug, int? excludeId = null);
        Task AddAsync(Article article);
        Task UpdateAsync(Article article);
    }
}