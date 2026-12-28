using System.Data;
using Cinema.Application.Common.Notifications;
using Cinema.Domain.Entities;
using Cinema.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Cinema.Application.Common.Interfaces;

public interface IApplicationDbContext
{
    DbSet<CinemaVenue> Cinemas { get; }
    DbSet<UserCinemaAssignment> UserCinemaAssignments { get; }
    DbSet<StaffAuditLog> StaffAuditLogs { get; }
    DbSet<Hall> Halls { get; }
    DbSet<Seat> Seats { get; }
    DbSet<SeatType> SeatTypes { get; }
    DbSet<Session> Sessions { get; }
    DbSet<SessionIncident> SessionIncidents { get; }
    DbSet<Movie> Movies { get; }
    DbSet<Genre> Genres { get; }
    DbSet<Country> Countries { get; }
    DbSet<MovieCountry> MovieCountries { get; }
    DbSet<Language> Languages { get; }
    DbSet<PricingItem> PricingItems { get; }
    DbSet<Order> Orders { get; }
    DbSet<CheckoutAttempt> CheckoutAttempts { get; }
    DbSet<CheckoutQuote> CheckoutQuotes { get; }
    DbSet<ReservationReceipt> ReservationReceipts { get; }
    DbSet<RefundOperation> RefundOperations { get; }
    DbSet<PaidCancellation> PaidCancellations { get; }
    DbSet<NotificationDelivery> NotificationDeliveries { get; }
    DbSet<User> Users { get; }
    DbSet<Ticket> Tickets { get; }
    DbSet<SeatLock> SeatLocks { get; }
    ChangeTracker ChangeTracker { get; }
    DbSet<Pricing> Pricings { get; }
    DbSet<HallTechnology> HallTechnologies { get; } 
    DbSet<Technology> Technologies { get; }
    Task<int> SaveChangesAsync(CancellationToken cancellationToken);
    DatabaseFacade Database { get; }
    Task<IDbContextTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken);
    void ClearChangeTracker();
    Task<IDbContextTransaction> BeginHallTransactionAsync(EntityId<Hall> hallId, CancellationToken cancellationToken);
}
