using GraphSync.Data.Configuration;
using GraphSync.Data.Models;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using System.Diagnostics;

namespace GraphSync.Data;

public class AppDbContext : DbContext
{
    public DbSet<Articulo> Articulos { get; set; }
    public DbSet<IdiomaArticulo> IdiomaArticulos { get; set; }
    public DbSet<Idioma> Idiomas { get; set; }
    public DbSet<Seccion> Secciones { get; set; }
    public DbSet<Precio> Precios { get; set; }
    public DbSet<Temporada> Temporadas { get; set; }
    public DbSet<TipoIdioma> TiposIdiomas { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder
            .UseSqlServer(
                @"Server=(localdb)\MSSQLLocalDB;Database=GraphSync;Trusted_Connection=True;TrustServerCertificate=True;", 
                sqlServerOptions =>
                {
                    //sqlServerOptions.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                })
            .LogTo(m => Debug.WriteLine(m), new[] { DbLoggerCategory.Database.Command.Name }, LogLevel.Information)
            .EnableSensitiveDataLogging(true);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new ArticuloConfiguration());
        modelBuilder.ApplyConfiguration(new IdiomaArticuloConfiguration());
        modelBuilder.ApplyConfiguration(new IdiomaConfiguration());
        modelBuilder.ApplyConfiguration(new SeccionConfiguration());
        modelBuilder.ApplyConfiguration(new StockConfiguration());
        modelBuilder.ApplyConfiguration(new PrecioConfiguration());
    }
}
