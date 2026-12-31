using MediatR;
using Cinema.Application.Common.Interfaces;

namespace Cinema.Application.AdminLoyalty.Commands
{
    public record ModifyUserPointsCommand(Guid UserId, string AdminId, int Points, string Reason, string? OperationId = null) 
        : IRequest<AdminModifyPointsDto>;

    public class ModifyUserPointsCommandHandler : IRequestHandler<ModifyUserPointsCommand, AdminModifyPointsDto>
    {
        private readonly IAdminLoyaltyService _adminLoyaltyService;
        private readonly IStaffAuditService? _auditService;

        public ModifyUserPointsCommandHandler(
            IAdminLoyaltyService adminLoyaltyService,
            IStaffAuditService? auditService = null)
        {
            _adminLoyaltyService = adminLoyaltyService;
            _auditService = auditService;
        }

        public async Task<AdminModifyPointsDto> Handle(ModifyUserPointsCommand request, CancellationToken cancellationToken)
        {
            if (!Guid.TryParse(request.AdminId, out var actorId) || actorId == Guid.Empty)
                throw new ArgumentException("A valid staff ID is required.", nameof(request));

            var result = await _adminLoyaltyService.ModifyPointsAsync(
                request.UserId, request.AdminId, request.Points, request.Reason, cancellationToken, request.OperationId);

            if (_auditService is not null)
            {
                await _auditService.RecordAsync(
                    actorId,
                    "LOYALTY_POINTS_ADJUSTED",
                    "User",
                    request.UserId.ToString(),
                    new { request.Points, request.Reason, request.OperationId, result.Balance },
                    cancellationToken);
            }

            return result;
        }
    }
}