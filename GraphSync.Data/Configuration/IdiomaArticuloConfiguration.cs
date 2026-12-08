using GraphSync.Data.Models;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GraphSync.Data.Configuration;

public class IdiomaArticuloConfiguration : IEntityTypeConfiguration<IdiomaArticulo>
{
    public void Configure(EntityTypeBuilder<IdiomaArticulo> builder)
    {
        builder.HasKey(i => new { i.ArticuloId, i.IdiomaId });

        builder.Property(i => i.Descripcion)
               .IsRequired()
               .HasMaxLength(100);

        builder.HasOne(i => i.Articulo)
               .WithMany(a => a.Idiomas)
               .HasForeignKey(i => i.ArticuloId);

        builder.HasOne(i => i.Idioma)
               .WithMany()
               .HasForeignKey(i => i.IdiomaId);
    }
}
