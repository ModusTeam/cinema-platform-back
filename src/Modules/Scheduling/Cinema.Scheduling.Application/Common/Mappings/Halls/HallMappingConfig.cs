using Cinema.Application.Halls.Dtos;
using Cinema.Domain.Entities;
using Mapster;

namespace Cinema.Application.Common.Mappings.Halls;

public class HallMappingConfig : IRegister
{
    public void Register(TypeAdapterConfig config)
    {
        config.NewConfig<Hall, HallDto>()
            .Map(dest => dest.Seats, src => src.Seats)
            .Map(dest => dest.Technologies, src => src.Technologies.Select(t => t.Technology))
            .Map(dest => dest.TotalCapacity, src => src.TotalCapacity)
            .Map(dest => dest.CinemaId, src => src.CinemaId.HasValue ? src.CinemaId.Value.Value : (Guid?)null)
            .Map(dest => dest.CinemaName, src => src.Cinema != null ? src.Cinema.Name : null)
            .Map(dest => dest.PhysicalCapacity, src => src.PhysicalCapacity > 0 ? src.PhysicalCapacity : src.Seats.Count)
            .Map(dest => dest.ServiceableCapacity, src => src.TotalCapacity);

        config.NewConfig<HallTechnology, TechnologyDto>()
            .Map(dest => dest, src => src.Technology);

        config.NewConfig<Seat, SeatDto>()
            .Map(dest => dest.Row, src => src.RowLabel)
            .Map(dest => dest.SeatTypeName, src => src.SeatType != null ? src.SeatType.Name : string.Empty);
    }
}