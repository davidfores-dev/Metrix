namespace HardwareHud.App.Models;

public enum Corner
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight
}

public enum HudDisplayMode
{
    /// <summary>Caja en la esquina elegida, con todos los datos activados.</summary>
    Advanced,

    /// <summary>Una sola línea pegada arriba del todo, ancho completo.</summary>
    Compact
}
