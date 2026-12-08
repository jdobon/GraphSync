using System;
using System.Collections.Generic;

namespace GraphSync.Data.Models;

public class Temporada
{
    public int TemporadaId { get; set; }
    public DateTime FechaInicio { get; set; }
    public DateTime FechaFin { get; set; }
    public string Descripcion { get; set; }

    public List<Precio> Precios { get; set; } = new();
}
