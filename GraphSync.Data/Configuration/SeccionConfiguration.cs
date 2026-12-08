using GraphSync.Data.Models;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GraphSync.Data.Configuration;

public class SeccionConfiguration : IEntityTypeConfiguration<Seccion>
{
    public void Configure(EntityTypeBuilder<Seccion> builder)
    {
        builder.HasKey(s => s.SeccionId);

        builder.Property(s => s.Descripcion)
               .IsRequired()
               .HasMaxLength(100);

        builder.Property(s => s.Abreviatura)
               .IsRequired()
               .HasMaxLength(10);
    }
}
