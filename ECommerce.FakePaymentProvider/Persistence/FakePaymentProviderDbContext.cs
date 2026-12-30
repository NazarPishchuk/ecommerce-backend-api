using ECommerce.FakePaymentProvider.Entities;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.FakePaymentProvider.Persistence;

public class FakePaymentProviderDbContext(
    DbContextOptions<FakePaymentProviderDbContext> options) : DbContext(options)
{
    public DbSet<PaymentSession> PaymentSessions => Set<PaymentSession>();

    public DbSet<ProviderRefund> Refunds => Set<ProviderRefund>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(
            typeof(FakePaymentProviderDbContext).Assembly);
    }
}
