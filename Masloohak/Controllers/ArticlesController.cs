using Masloohak.Core.DTOs;
using Masloohak.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Masloohak.API.Controllers
{
    [Route("api/articles")]
    [ApiController]
    public class ArticlesController : ControllerBase
    {
        private readonly IArticleService _articleService;

        public ArticlesController(IArticleService articleService)
        {
            _articleService = articleService;
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> GetAll([FromQuery] string? search, [FromQuery] string? sort, [FromQuery] int page = 1, [FromQuery] int pageSize = 10)
        {
            var (articles, totalCount) = await _articleService.GetAdminArticlesAsync(search, sort, page, pageSize);
            return Ok(new { totalCount, page, pageSize, articles });
        }

        [HttpGet("{id:int}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetById(int id)
        {
            var article = await _articleService.GetAdminArticleByIdAsync(id);
            if (article == null) return NotFound(new { message = "Article not found." });
            return Ok(article);
        }

        [HttpPost]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Create([FromForm] CreateArticleDto dto)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var created = await _articleService.CreateArticleAsync(dto);
            return CreatedAtAction(nameof(GetById), new { id = created.ArticleId }, created);
        }

        [HttpPut("{id:int}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Update(int id, [FromForm] UpdateArticleDto dto)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var success = await _articleService.UpdateArticleAsync(id, dto);
            if (!success) return NotFound(new { message = "Article not found." });
            return Ok(new { message = "Article updated successfully." });
        }

        [HttpDelete("{id:int}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Delete(int id)
        {
            var success = await _articleService.SoftDeleteArticleAsync(id);
            if (!success) return NotFound(new { message = "Article not found." });
            return Ok(new { message = "Article deleted successfully." });
        }
    }
}