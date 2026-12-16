using Xunit;
using IMed.Api.WebApi.Http;

namespace IMed.Api.IntegrationTests.Http;

/// <summary>
/// El mensaje de una <see cref="ArgumentException"/> llega a la pantalla: sin la cola
/// "(Parameter 'x')" que .NET agrega para quien programa.
/// </summary>
public sealed class ArgumentExceptionMessagesTests
{
    [Fact]
    public void Quita_el_nombre_del_parametro()
    {
        var ex = new ArgumentException("Un artículo vendible necesita su tributo.", "taxCodeId");

        Assert.Equal("Un artículo vendible necesita su tributo.", ex.ParaUsuario());
    }

    [Fact]
    public void Sin_parametro_deja_el_mensaje_como_esta()
    {
        var ex = new ArgumentException("La fecha de nacimiento es obligatoria.");

        Assert.Equal("La fecha de nacimiento es obligatoria.", ex.ParaUsuario());
    }

    [Fact]
    public void Tambien_en_las_derivadas()
    {
        var ex = new ArgumentOutOfRangeException("cantidad", "La cantidad debe ser mayor que cero.");

        Assert.Equal("La cantidad debe ser mayor que cero.", ex.ParaUsuario());
    }
}
