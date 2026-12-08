namespace GraphSync.Data.Models;

public class Precio
{
    public int PrecioId { get; set; }
    public int ArticuloId { get; set; }

    public decimal Valor { get; set; }

    public int? TemporadaId { get; set; }
    public Temporada Temporada { get; set; }

    public Articulo Articulo { get; set; }
}
