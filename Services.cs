namespace Benefits;

// Shared wire contracts. Only the service owning a fixture reads it.
public record RateSheet(string GroupId, string Name, int Revision, Plan[] Plans);
public record Plan(string Code, string Label, int MonthlyHalalas);
public record Census(string GroupId, int RateRevision, SeatCount[] Counts);
public record SeatCount(string Code, int Seats);

internal static class Catalogue
{
    public static void Map(WebApplication app)
    {
        Plan[] rates = [new("core", "Core", 22_500), new("plus", "Plus", 37_500)];
        var sheets = new Dictionary<string, RateSheet>
        {
            ["grove"] = new("grove", "Grove Works", 4, rates),
            ["aster"] = new("aster", "Aster Lab", 2, rates),
            ["mesa"] = new("mesa", "Mesa Studio", 6, rates)
        };
        app.MapGet("/v1/groups/{id}/rates", (string id) =>
            sheets.TryGetValue(id, out var result) ? Results.Ok(result) : Results.NotFound());
    }
}

internal static class Enrollment
{
    public static void Map(WebApplication app, int delayMs)
    {
        // Return Plus first to catch accidental joins by array position.
        var snapshots = new Dictionary<string, Census>
        {
            ["grove"] = new("grove", 4, [new("plus", 14), new("core", 86)]),
            ["aster"] = new("aster", 2, [new("plus", 0), new("core", 0)]),
            ["mesa"] = new("mesa", 5, [new("plus", 7), new("core", 52)])
        };
        app.MapGet("/v1/groups/{id}/seats", async Task<IResult> (string id, CancellationToken token) =>
        {
            await Task.Delay(delayMs, token);
            return snapshots.TryGetValue(id, out var result) ? Results.Ok(result) : Results.NotFound();
        });
    }
}
