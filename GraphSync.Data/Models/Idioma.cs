namespace GraphSync.Data.Models;

public class Idioma
{
    public int IdiomaId { get; set; }
    public string Descripcion { get; set; }

    public int TipoIdiomaId { get; set; }
    public TipoIdioma TipoIdioma { get; set; }
}
