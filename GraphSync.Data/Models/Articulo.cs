namespace GraphSync.Data.Models;

public class Articulo
{
    public Articulo()
    {
        Idiomas = new List<IdiomaArticulo>();
        Precios = new List<Precio>();
    }

    public int ArticuloId { get; set; }
    public int SeccionId { get; set; }
    public int StockId { get; set; }

    public string Referencia { get; set; }
    public string Descripcion { get; set; }

    public MetaData MetaData { get; set; }
    public List<Precio> Precios { get; set; }

    public Seccion Seccion { get; set; }
    public Stock Stock { get; set; }
    public List<IdiomaArticulo> Idiomas { get; set; }
}
