using GraphSync.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GraphSync.Data.Configuration;

public class PrecioConfiguration : IEntityTypeConfiguration<Precio>
{
    public void Configure(EntityTypeBuilder<Precio> builder)
    {
        builder.HasKey(p => p.PrecioId);

        builder.Property(p => p.Valor).HasColumnType("decimal(18,2)");

        builder.HasOne(p => p.Temporada)
               .WithMany(t => t.Precios)
               .HasForeignKey(p => p.TemporadaId);

        builder.HasOne(p => p.Articulo)
               .WithMany(a => a.Precios)
               .HasForeignKey(p => p.ArticuloId);
    }
}
