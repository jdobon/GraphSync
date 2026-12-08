using GraphSync.Data.Models;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GraphSync.Data.Configuration;

public class IdiomaConfiguration : IEntityTypeConfiguration<Idioma>
{
    public void Configure(EntityTypeBuilder<Idioma> builder)
    {
        builder.HasKey(i => i.IdiomaId);

        builder.Property(i => i.Descripcion)
               .IsRequired()
               .HasMaxLength(50);

        builder.HasOne(i => i.TipoIdioma)
               .WithMany()
               .HasForeignKey(i => i.TipoIdiomaId);
    }
}
