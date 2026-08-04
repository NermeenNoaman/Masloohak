using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Masloohak.Infrastructure.Repositories
{
    public class ArticleRepository : IArticleRepository
    {
        private readonly MasloohakDbContext _context;

        public ArticleRepository(MasloohakDbContext context)
        {
            _context = context;
        }

        public async Task<IEnumerable<Article>> GetAllAdminAsync(string? search, string? sort, int page, int pageSize)
        {
            var query = _context.Articles.Where(a => !a.IsDeleted).AsQueryable();

            if (!string.IsNullOrWhiteSpace(search))
            {
                query = query.Where(a => a.Title.Contains(search));
            }

            query = sort?.ToLower() switch
            {
                "oldest" => query.OrderBy(a => a.CreatedAt),
                "title" => query.OrderBy(a => a.Title),
                _ => query.OrderByDescending(a => a.CreatedAt)
            };

            return await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        }

        public async Task<int> GetCountAdminAsync(string? search)
        {
            var query = _context.Articles.Where(a => !a.IsDeleted).AsQueryable();
            if (!string.IsNullOrWhiteSpace(search))
            {
                query = query.Where(a => a.Title.Contains(search));
            }
            return await query.CountAsync();
        }

        public async Task<Article?> GetByIdAsync(int id) =>
            await _context.Articles.FirstOrDefaultAsync(a => a.ArticleId == id && !a.IsDeleted);

        public async Task<Article?> GetBySlugAsync(string slug) =>
            await _context.Articles.FirstOrDefaultAsync(a => a.Slug == slug && !a.IsDeleted);

        public async Task<bool> SlugExistsAsync(string slug, int? excludeId = null)
        {
            return await _context.Articles.AnyAsync(a => a.Slug == slug && (!excludeId.HasValue || a.ArticleId != excludeId.Value));
        }

        public async Task AddAsync(Article article)
        {
            await _context.Articles.AddAsync(article);
            await _context.SaveChangesAsync();
        }

        public async Task UpdateAsync(Article article)
        {
            _context.Articles.Update(article);
            await _context.SaveChangesAsync();
        }
    }
}