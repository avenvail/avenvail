using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Avenvail.Api.Data;

/// <summary>Lets <c>dotnet ef</c> build the model without running the app's startup and configuration checks.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AvenvailDbContext>
{
    public AvenvailDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AvenvailDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
