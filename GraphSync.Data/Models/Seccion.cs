namespace GraphSync.Data.Models;

public class Seccion
{
    public int SeccionId { get; set; }
    public string Descripcion { get; set; }
    public string Abreviatura { get; set; }

    public List<Articulo> Articulos { get; set; }
}
