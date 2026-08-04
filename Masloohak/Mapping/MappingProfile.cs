using AutoMapper;
using Masloohak.Core.DTOs;
using Masloohak.Core.Entities;

namespace Masloohak.API.Mapping
{
    public class ArticleMappingProfile : Profile
    {
        public ArticleMappingProfile()
        {
            CreateMap<Article, ArticleDto>();
            CreateMap<Article, ArticleListDto>();

            CreateMap<CreateArticleDto, Article>()
                .ForMember(dest => dest.CoverImageUrl, opt => opt.Ignore())
                .ForMember(dest => dest.Slug, opt => opt.Ignore());

            CreateMap<UpdateArticleDto, Article>()
                .ForMember(dest => dest.CoverImageUrl, opt => opt.Ignore())
                .ForMember(dest => dest.Slug, opt => opt.Ignore());
        }
    }
}