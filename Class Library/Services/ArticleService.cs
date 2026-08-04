using Masloohak.Core.DTOs;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Helpers;

namespace Masloohak.Infrastructure.Services
{
    public class ArticleService : IArticleService
    {
        private readonly IArticleRepository _repository;
        private readonly ICloudinaryService _cloudinaryService;

        public ArticleService(IArticleRepository repository, ICloudinaryService cloudinaryService)
        {
            _repository = repository;
            _cloudinaryService = cloudinaryService;
        }

        public async Task<(IEnumerable<ArticleListDto> Articles, int TotalCount)> GetAdminArticlesAsync(string? search, string? sort, int page, int pageSize)
        {
            var articles = await _repository.GetAllAdminAsync(search, sort, page, pageSize);
            var totalCount = await _repository.GetCountAdminAsync(search);

            var dtos = articles.Select(a => new ArticleListDto
            {
                ArticleId = a.ArticleId,
                Title = a.Title,
                Slug = a.Slug,
                Summary = a.Summary,
                CoverImageUrl = a.CoverImageUrl,
                CreatedAt = a.CreatedAt
            });

            return (dtos, totalCount);
        }

        public async Task<ArticleDto?> GetAdminArticleByIdAsync(int id)
        {
            var a = await _repository.GetByIdAsync(id);
            return a == null ? null : MapToDto(a);
        }

        public async Task<ArticleDto> CreateArticleAsync(CreateArticleDto dto)
        {
            string imageUrl = await _cloudinaryService.UploadImageAsync(dto.CoverImage);
            string baseSlug = SlugHelper.GenerateSlug(dto.Title);
            string uniqueSlug = baseSlug;
            int counter = 1;

            while (await _repository.SlugExistsAsync(uniqueSlug))
            {
                uniqueSlug = $"{baseSlug}-{counter}";
                counter++;
            }

            var article = new Article
            {
                Title = dto.Title,
                Slug = uniqueSlug,
                Summary = dto.Summary,
                Content = dto.Content,
                CoverImageUrl = imageUrl,
                MetaTitle = dto.MetaTitle,
                MetaDescription = dto.MetaDescription,
                CreatedAt = DateTime.UtcNow,
                IsDeleted = false
            };

            await _repository.AddAsync(article);
            return MapToDto(article);
        }

        public async Task<bool> UpdateArticleAsync(int id, UpdateArticleDto dto)
        {
            var article = await _repository.GetByIdAsync(id);
            if (article == null) return false;

            if (article.Title != dto.Title)
            {
                string baseSlug = SlugHelper.GenerateSlug(dto.Title);
                string uniqueSlug = baseSlug;
                int counter = 1;

                while (await _repository.SlugExistsAsync(uniqueSlug, id))
                {
                    uniqueSlug = $"{baseSlug}-{counter}";
                    counter++;
                }
                article.Slug = uniqueSlug;
            }

            if (dto.CoverImage != null)
            {
                if (!string.IsNullOrEmpty(article.CoverImageUrl))
                {
                    await _cloudinaryService.DeleteImageAsync(article.CoverImageUrl);
                }
                article.CoverImageUrl = await _cloudinaryService.UploadImageAsync(dto.CoverImage);
            }

            article.Title = dto.Title;
            article.Summary = dto.Summary;
            article.Content = dto.Content;
            article.MetaTitle = dto.MetaTitle;
            article.MetaDescription = dto.MetaDescription;
            article.UpdatedAt = DateTime.UtcNow;

            await _repository.UpdateAsync(article);
            return true;
        }

        public async Task<bool> SoftDeleteArticleAsync(int id)
        {
            var article = await _repository.GetByIdAsync(id);
            if (article == null) return false;

            article.IsDeleted = true;
            article.UpdatedAt = DateTime.UtcNow;
            await _repository.UpdateAsync(article);
            return true;
        }

        public async Task<ArticleDto?> GetPublicArticleBySlugAsync(string slug)
        {
            var a = await _repository.GetBySlugAsync(slug);
            return a == null ? null : MapToDto(a);
        }

        public async Task<IEnumerable<ArticleListDto>> GetPublicArticlesAsync()
        {
            var articles = await _repository.GetAllAdminAsync(null, "newest", 1, int.MaxValue);

            return articles.Select(a => new ArticleListDto
            {
                ArticleId = a.ArticleId,
                Title = a.Title,
                Slug = a.Slug,
                Summary = a.Summary,
                CoverImageUrl = a.CoverImageUrl,
                CreatedAt = a.CreatedAt
            });
        }

        private static ArticleDto MapToDto(Article a) => new()
        {
            ArticleId = a.ArticleId,
            Title = a.Title,
            Slug = a.Slug,
            Summary = a.Summary,
            Content = a.Content,
            CoverImageUrl = a.CoverImageUrl,
            MetaTitle = a.MetaTitle,
            MetaDescription = a.MetaDescription,
            CreatedAt = a.CreatedAt,
            UpdatedAt = a.UpdatedAt
        };
    }
}