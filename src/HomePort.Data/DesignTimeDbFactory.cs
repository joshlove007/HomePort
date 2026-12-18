using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace HomePort.Data;

/// <summary>Lets <c>dotnet ef</c> build the model without starting the web app. Not used at runtime.</summary>
internal sealed class DesignTimeDbFactory : IDesignTimeDbContextFactory<HomePortDb>
{
    public HomePortDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<HomePortDb>().UseSqlite("Data Source=design-time.db").Options);
}
