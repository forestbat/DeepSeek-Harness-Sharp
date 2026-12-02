using Dsh.Fabric.Services;

namespace Dsh.Gui.ViewModels;

public sealed record FabricRemoteOperation(FabricServiceOperations.Operation Definition, IReadOnlyList<FabricFieldViewModel> Fields)
{
    public string Family => Definition.Family;
    public string Name => Definition.Name;
    public string Label => $"{Family} / {Name}";
    public bool IsMutation => Definition.IsMutation;

    public FabricServiceOperations.PreparedForm Prepare()
        => Definition.PrepareForm(Fields.ToDictionary(field => field.Name, field => field.BuildValue(), StringComparer.Ordinal));

    public static IReadOnlyList<FabricRemoteOperation> Create()
        => FabricServiceOperations.All.Select(operation =>
            new FabricRemoteOperation(operation, operation.FormFields.Select(CreateField).ToArray())).ToArray();

    private static FabricFieldViewModel CreateField(FabricServiceOperations.FormField definition)
    {
        var field = new FabricFieldViewModel(definition.Name, definition.Schema);
        if (definition.InitialNumber is { } value)
            field.Number = value;
        return field;
    }
}
