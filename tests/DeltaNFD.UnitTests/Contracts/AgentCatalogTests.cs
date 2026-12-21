using System.Text.Json;
using DeltaNFD.AgentBridge;

namespace DeltaNFD.UnitTests.Contracts;

[Trait("Category", "Contracts")]
public sealed class AgentCatalogTests
{
    [Fact]
    public void ActionsEnumerateAllSchemasIncludingEnumsWithoutThrowing()
    {
        var actions = AgentCatalog.Actions;
        Assert.NotEmpty(actions);

        var enumCount = 0;
        foreach (var action in actions)
        {
            Assert.False(string.IsNullOrWhiteSpace(action.Name));
            Assert.Equal(JsonValueKind.Object, action.InputSchema.ValueKind);
            Assert.True(action.InputSchema.TryGetProperty("properties", out var props));
            Assert.Equal(JsonValueKind.Object, props.ValueKind);
            enumCount += CountAndValidateEnums(action.InputSchema);
        }

        Assert.True(enumCount > 0, "Expected at least one enum schema in AgentCatalog actions.");

        // Read-only status action validates empty JSON object; unknown action is rejected.
        var validated = AgentCatalog.Validate("app.status", JsonDocument.Parse("{}").RootElement);
        Assert.Equal(JsonValueKind.Object, validated.ValueKind);
        Assert.Throws<ArgumentException>(() => AgentCatalog.Validate("app.nonexistent.action", validated));
    }

    private static int CountAndValidateEnums(JsonElement element)
    {
        var count = 0;
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("enum", out var enumArray))
            {
                Assert.Equal(JsonValueKind.Array, enumArray.ValueKind);
                Assert.True(enumArray.GetArrayLength() > 0);
                foreach (var item in enumArray.EnumerateArray())
                {
                    Assert.Equal(JsonValueKind.String, item.ValueKind);
                    Assert.False(string.IsNullOrWhiteSpace(item.GetString()));
                }
                count++;
            }

            foreach (var prop in element.EnumerateObject())
            {
                count += CountAndValidateEnums(prop.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                count += CountAndValidateEnums(item);
            }
        }

        return count;
    }
}
