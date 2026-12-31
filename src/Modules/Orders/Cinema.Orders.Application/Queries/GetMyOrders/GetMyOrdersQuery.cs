using Cinema.Application.Orders.Dtos;
using Cinema.Domain.Shared;
using MediatR;

namespace Cinema.Application.Orders.Queries.GetMyOrders;

public record GetMyOrdersQuery(int? Limit = null, int? Skip = null, string? Cursor = null) : IRequest<Result<OrderHistoryVm>>;

public class OrderHistoryVm
{
    public List<OrderDto> ActiveOrders { get; set; } = new();
    public List<OrderDto> PastOrders { get; set; } = new();
    public int TotalActiveCount { get; set; }
    public int TotalPastCount { get; set; }
    public string? NextPastCursor { get; set; }
}