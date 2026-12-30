using MediatR;
using Microsoft.EntityFrameworkCore;
using Cinema.Application.Common.Interfaces;

namespace Cinema.Application.AdminLoyalty.Queries
{
    public record GetAdminUsersQuery(int Limit, int Skip, string? TierFilter, string? EmailSearch) : IRequest<AdminUsersListDto>;

    public class GetAdminUsersQueryHandler : IRequestHandler<GetAdminUsersQuery, AdminUsersListDto>
    {
        public const int UserIdChunkSize = 500;
        private readonly IAdminLoyaltyService _adminLoyaltyService;
        private readonly IApplicationDbContext _context; 

        public GetAdminUsersQueryHandler(IAdminLoyaltyService adminLoyaltyService, IApplicationDbContext context)
        {
            _adminLoyaltyService = adminLoyaltyService;
            _context = context;
        }

        private async Task<List<Guid>> FindUserIdsAsync(string emailSearch, CancellationToken ct)
        {
            var searchLower = emailSearch.ToLower();
            var filteredUserIds = new List<Guid>();
            Guid? lastUserId = null;

            // Read matching user IDs in bounded SQL chunks ordered by stable key.
            while (true)
            {
                var query = _context.Users.AsNoTracking()
                    .Where(u => (u.Email != null && u.Email.ToLower().Contains(searchLower))
                             || (u.UserName != null && u.UserName.ToLower().Contains(searchLower)));
                if (lastUserId.HasValue)
                {
                    var cursor = lastUserId.Value;
                    query = query.Where(u => u.Id.CompareTo(cursor) > 0);
                }

                var chunk = await query
                    .OrderBy(u => u.Id)
                    .Take(UserIdChunkSize)
                    .Select(u => u.Id)
                    .ToListAsync(ct);

                if (chunk.Count == 0) break;
                filteredUserIds.AddRange(chunk);
                lastUserId = chunk[^1];
                if (chunk.Count < UserIdChunkSize) break;
            }
            return filteredUserIds;
        }

        public async Task<AdminUsersListDto> Handle(GetAdminUsersQuery request, CancellationToken ct)
        {
            int limit = request.Limit <= 0 ? 50 : Math.Min(request.Limit, 100);
            int skip = Math.Max(request.Skip, 0);

            List<Guid>? filteredUserIds = null;

            if (!string.IsNullOrWhiteSpace(request.EmailSearch))
            {
                filteredUserIds = await FindUserIdsAsync(request.EmailSearch, ct);
                if (filteredUserIds.Count == 0)
                {
                    return new AdminUsersListDto(new List<AdminUserProfileDto>(), 0);
                }
            }

            AdminUsersListDto loyaltyData;
            if (filteredUserIds is not null && filteredUserIds.Count > UserIdChunkSize)
            {
                // Bounded RPC chunks while preserving global (LifetimePoints DESC, UserId ASC) ordering and exact TotalCount.
                var merged = new List<AdminUserProfileDto>();
                int exactTotal = 0;
                int neededPerChunk = (int)Math.Min((long)skip + limit, UserIdChunkSize);

                for (int offset = 0; offset < filteredUserIds.Count; offset += UserIdChunkSize)
                {
                    var idChunk = filteredUserIds.Skip(offset).Take(UserIdChunkSize).ToList();
                    int chunkTotal = 0;
                    for (int innerSkip = 0; innerSkip < neededPerChunk; innerSkip += 100)
                    {
                        int pageTake = Math.Min(100, neededPerChunk - innerSkip);
                        var page = await _adminLoyaltyService.GetUsersAsync(pageTake, innerSkip, request.TierFilter, idChunk, ct);
                        chunkTotal = page.TotalCount;
                        merged.AddRange(page.Profiles);
                        if (page.Profiles.Count() < pageTake) break;
                    }
                    exactTotal += chunkTotal;
                }

                var pagedProfiles = merged
                    .OrderByDescending(p => p.LifetimePoints)
                    .ThenBy(p => p.UserId)
                    .Skip(skip)
                    .Take(limit)
                    .ToList();
                loyaltyData = new AdminUsersListDto(pagedProfiles, exactTotal);
            }
            else
            {
                loyaltyData = await _adminLoyaltyService.GetUsersAsync(limit, skip, request.TierFilter, filteredUserIds, ct);
            }

            if (!loyaltyData.Profiles.Any())
            {
                return new AdminUsersListDto(new List<AdminUserProfileDto>(), loyaltyData.TotalCount);
            }

            var resultUserIds = loyaltyData.Profiles.Select(p => p.UserId).ToList();

            var usersFromDb = await _context.Users
                .AsNoTracking()
                .Where(u => resultUserIds.Contains(u.Id))
                .Select(u => new { u.Id, u.Email, u.UserName })
                .ToListAsync(ct);

            var usersById = usersFromDb.ToDictionary(u => u.Id);
            var enrichedProfiles = loyaltyData.Profiles.Select(lp => 
            {
                usersById.TryGetValue(lp.UserId, out var dbUser);
                return new AdminUserProfileDto(
                    lp.UserId, 
                    dbUser?.Email ?? "Unknown", 
                    dbUser?.UserName ?? "Unknown", 
                    lp.Tier, 
                    lp.Balance, 
                    lp.LifetimePoints
                );
            }).ToList();

            return new AdminUsersListDto(enrichedProfiles, loyaltyData.TotalCount);
        }
    }
}