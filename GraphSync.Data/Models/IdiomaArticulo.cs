namespace GraphSync.Data.Models;

public class IdiomaArticulo
{
    public int IdiomaId { get; set; }
    public int ArticuloId { get; set; }

    public string Descripcion { get; set; }

    public Articulo Articulo { get; set; }
    public Idioma Idioma { get; set; }
}
