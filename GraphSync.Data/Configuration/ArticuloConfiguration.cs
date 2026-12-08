using GraphSync.Data.Models;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GraphSync.Data.Configuration;

public class ArticuloConfiguration : IEntityTypeConfiguration<Articulo>
{
    public void Configure(EntityTypeBuilder<Articulo> builder)
    {
        builder.HasKey(a => a.ArticuloId);

        builder.Property(a => a.Referencia)
               .IsRequired()
               .HasMaxLength(50);

        builder.HasOne(a => a.Seccion)
               .WithMany(s => s.Articulos)
               .HasForeignKey(a => a.SeccionId);

        builder.HasMany(a => a.Idiomas)
               .WithOne(i => i.Articulo)
               .HasForeignKey(i => i.ArticuloId);

        builder.OwnsOne(e => e.MetaData, ownedBuilder =>
        {
            ownedBuilder.ToJson();
            ownedBuilder.Property(e => e.MetaStr).HasMaxLength(100);
        });

        // Map Precios as separate entity with FK to Articulo
        builder.HasMany<Precio>()
               .WithOne(p => p.Articulo)
               .HasForeignKey(p => p.ArticuloId);

        builder.HasOne(a => a.Stock)
               .WithOne()
               .HasForeignKey<Articulo>(a => a.StockId);
    }
}
