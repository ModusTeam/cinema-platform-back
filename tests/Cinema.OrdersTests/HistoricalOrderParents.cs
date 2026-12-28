using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinema.OrdersTests;

internal static class HistoricalOrderParents
{
    // Both pinned schemas predate the current user, hall and pricing mappings.
    public static Task InsertAsync(ApplicationDbContext db, Guid userId, EntityId<Session> sessionId, CancellationToken ct)
    {
        Guid movie = Guid.NewGuid();
        Guid hall = Guid.NewGuid();
        Guid pricing = Guid.NewGuid();
        DateTime start = DateTime.UtcNow.AddDays(2);
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AspNetUsers" (id,user_name,email_confirmed,phone_number_confirmed,two_factor_enabled,lockout_enabled,access_failed_count)
                VALUES ({userId},'migration-test',false,false,false,false,0);
            INSERT INTO movies (id,title,description,duration_minutes,release_year,rating,status,is_deleted)
                VALUES ({movie},'Migration','Historical fixture',90,2026,0,0,false);
            INSERT INTO halls (id,name,total_capacity,is_active) VALUES ({hall},'Migration',10,true);
            INSERT INTO pricings (id,name) VALUES ({pricing},'Migration');
            INSERT INTO sessions (id,start_time,end_time,occupancy_end_time,status,movie_id,hall_id,pricing_id)
                VALUES ({sessionId.Value},{start},{start.AddHours(2)},{start.AddMinutes(140)},0,{movie},{hall},{pricing});
            """, ct);
    }
}
