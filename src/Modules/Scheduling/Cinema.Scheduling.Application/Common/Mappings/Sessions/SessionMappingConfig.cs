using Cinema.Application.Sessions.Dtos;
using Cinema.Domain.Entities;
using Mapster;

namespace Cinema.Application.Common.Mappings.Sessions;

public class SessionMappingConfig : IRegister
{
    public void Register(TypeAdapterConfig config)
    {
        config.NewConfig<Session, SessionDto>()
            .Map(dest => dest.Id, src => src.Id.Value)
            .Map(dest => dest.MovieId, src => src.MovieId.Value)
            .Map(dest => dest.HallId, src => src.HallId.Value)
            .Map(dest => dest.PricingId, src => src.PricingId.Value)
            .Map(dest => dest.Status, src => src.Status.ToString())
            .Map(dest => dest.MovieTitle, src => src.Movie != null ? src.Movie.Title : string.Empty)
            .Map(dest => dest.HallName, src => src.Hall != null ? src.Hall.Name : string.Empty)
            .Map(dest => dest.PricingName, src => src.Pricing != null ? src.Pricing.Name : string.Empty)
            .Map(dest => dest.EventType, src => src.EventType)
            .Map(dest => dest.FormatTechnologyId, src => src.FormatTechnologyId.HasValue ? src.FormatTechnologyId.Value.Value : (Guid?)null)
            .Map(dest => dest.FormatTechnologyName, src => src.FormatTechnology != null ? src.FormatTechnology.Name : null)
            .Map(dest => dest.AudioLanguageId, src => src.AudioLanguageId.HasValue ? src.AudioLanguageId.Value.Value : (Guid?)null)
            .Map(dest => dest.AudioLanguageCode, src => src.AudioLanguage != null ? src.AudioLanguage.Code : null)
            .Map(dest => dest.SubtitleLanguageId, src => src.SubtitleLanguageId.HasValue ? src.SubtitleLanguageId.Value.Value : (Guid?)null)
            .Map(dest => dest.SubtitleLanguageCode, src => src.SubtitleLanguage != null ? src.SubtitleLanguage.Code : null);
    }
}