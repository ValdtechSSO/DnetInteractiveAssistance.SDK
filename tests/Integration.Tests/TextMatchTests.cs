using InteractiveAssistance.Agent;

namespace Integration.Tests;

public class TextMatchTests
{
    [Theory]
    [InlineData("¿Cómo creo un cliente?", "Crear un cliente", 1)]
    [InlineData("¿Cómo importo clientes desde Excel?", "Importar clientes", 1)]
    [InlineData("quiero AÑADIR a un Cliente nuevo", "añado clientes", 1)]
    [InlineData("¿Es obligatoria la dirección?", "dirección obligatorio", 1)]
    [InlineData("borrar cliente", "Crear un cliente", 0.5)]
    [InlineData("¿Cuánto cuesta el plan?", "Crear un cliente", 0)]
    [InlineData("", "Crear un cliente", 0)]
    [InlineData("cliente", "¿?", 0)]
    public void Scores(string question, string phrase, double expected) => Assert.Equal(expected, TextMatch.Score(question, phrase));
}
