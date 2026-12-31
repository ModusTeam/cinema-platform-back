using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Domain.Exceptions;

namespace Cinema.Domain.Services;

public class SeatLayoutService
{
    public List<Seat> GenerateRectangularGrid(
        int rows,
        int seatsPerRow,
        EntityId<Hall> hallId,
        EntityId<SeatType> defaultSeatTypeId,
        Func<int, int, EntityId<Seat>>? seatIdFactory = null)
    {
        if (rows <= 0 || seatsPerRow <= 0)
            throw new DomainException("Rows and seats per row must be greater than zero.");

        var seats = new List<Seat>();

        for (var row = 1; row <= rows; row++)
        {
            for (var number = 1; number <= seatsPerRow; number++)
            {
                var seatId = seatIdFactory?.Invoke(row, number) ?? EntityId<Seat>.New();
                
                var seat = Seat.New(
                    id: seatId,
                    rowLabel: row.ToString(),
                    number: number,
                    gridX: number,
                    gridY: row,
                    status: SeatStatus.Active,
                    hallId: hallId,
                    seatTypeId: defaultSeatTypeId
                );

                seats.Add(seat);
            }
        }

        return seats;
    }

    public List<Seat> GenerateSparseLayout(
        IEnumerable<(int GridX, int GridY, EntityId<SeatType> SeatTypeId)> coordinates,
        EntityId<Hall> hallId,
        Func<int, int, EntityId<Seat>>? seatIdFactory = null)
    {
        var seats = new List<Seat>();
        int currentRow = 0;
        int number = 0;

        foreach (var coordinate in coordinates.OrderBy(s => s.GridY).ThenBy(s => s.GridX))
        {
            if (coordinate.GridY != currentRow)
            {
                currentRow = coordinate.GridY;
                number = 0;
            }

            var seatNumber = ++number;
            seats.Add(Seat.New(
                seatIdFactory?.Invoke(currentRow, seatNumber) ?? EntityId<Seat>.New(),
                currentRow.ToString(),
                seatNumber,
                coordinate.GridX,
                coordinate.GridY,
                SeatStatus.Active,
                hallId,
                coordinate.SeatTypeId));
        }

        return seats;
    }

    /// <summary>
    /// Generates a row-by-row seat layout with 1-column GridX aisle gaps between contiguous seat blocks.
    /// Aisles do not create dummy Seat records; seat Number stays strictly sequential (1..N) in every row.
    /// </summary>
    public List<Seat> GenerateAisleLayout(
        int rows,
        IReadOnlyList<int> blockSizes,
        Func<int, EntityId<SeatType>> rowSeatTypeResolver,
        EntityId<Hall> hallId,
        Func<int, int, EntityId<Seat>>? seatIdFactory = null)
    {
        if (rows <= 0)
            throw new DomainException("Rows must be greater than zero.");
        if (blockSizes is null || blockSizes.Count == 0 || blockSizes.Any(b => b <= 0))
            throw new DomainException("Block sizes must contain at least one positive seat block.");

        var coordinates = new List<(int GridX, int GridY, EntityId<SeatType> SeatTypeId)>();
        for (var row = 1; row <= rows; row++)
        {
            var seatTypeId = rowSeatTypeResolver(row);
            int gridX = 1;
            for (var blockIndex = 0; blockIndex < blockSizes.Count; blockIndex++)
            {
                if (blockIndex > 0) gridX++; // Skip one GridX column for aisle
                for (var i = 0; i < blockSizes[blockIndex]; i++)
                {
                    coordinates.Add((gridX++, row, seatTypeId));
                }
            }
        }

        return GenerateSparseLayout(coordinates, hallId, seatIdFactory);
    }
}
