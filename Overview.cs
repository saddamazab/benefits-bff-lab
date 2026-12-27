using System.Net;
using System.Text.Json;

namespace Benefits;

internal static class Overview
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // A missing numeric property must not become a valid zero.
        RespectRequiredConstructorParameters = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };

    private record Read<T>(string Status, T? Data = null) where T : class;
    private record Row(string Plan, string Label, int MonthlyHalalas, int? Seats, long? TotalHalalas);

    public static void Map(WebApplication app, int budgetMs)
    {
        app.MapGet("/v1/groups/{id}/overview", async Task<IResult>
            (string id, IHttpClientFactory clients, CancellationToken requestAborted) =>
        {
            if (id.Length is < 1 or > 32 || id.Any(c => c is < 'a' or > 'z'))
                return Results.BadRequest(new { reason = "invalid_group" });

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            budget.CancelAfter(budgetMs);
            var rates = Fetch<RateSheet>(clients, "catalogue", $"/v1/groups/{id}/rates", budget.Token);
            var seats = Fetch<Census>(clients, "enrollment", $"/v1/groups/{id}/seats", budget.Token);
            await Task.WhenAll(rates, seats);
            requestAborted.ThrowIfCancellationRequested();
            return Compose(id, await rates, await seats);
        });
    }

    private static async Task<Read<T>> Fetch<T>(IHttpClientFactory clients, string service, string path,
        CancellationToken token) where T : class
    {
        using var http = clients.CreateClient(service);
        try
        {
            using var response = await http.GetAsync(path, token);
            if (response.StatusCode == HttpStatusCode.NotFound) return new("not_found");
            if (!response.IsSuccessStatusCode) return new("unavailable");
            var body = await response.Content.ReadFromJsonAsync<T>(Json, token);
            return body is null ? new("invalid_contract") : new("ok", body);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new("timeout"); }
        catch (HttpRequestException) { return new("unavailable"); }
        catch (JsonException) { return new("invalid_contract"); }
        catch (InvalidOperationException) { return new("invalid_contract"); } // Unsupported charset.
    }

    private static IResult Compose(string id, Read<RateSheet> rates, Read<Census> seats)
    {
        var sheet = rates.Data;
        if (sheet is null)
        {
            int status = rates.Status switch { "not_found" => 404, "timeout" => 504, _ => 502 };
            return Results.Json(new { dependency = "catalogue", reason = rates.Status }, statusCode: status);
        }
        if (sheet.GroupId != id || string.IsNullOrWhiteSpace(sheet.Name) || sheet.Revision <= 0 ||
            sheet.Plans is not { Length: > 0 and <= 50 } ||
            sheet.Plans.Any(p => p is null || string.IsNullOrWhiteSpace(p.Code) ||
                string.IsNullOrWhiteSpace(p.Label) || p.MonthlyHalalas is < 0 or > 10_000_000) ||
            sheet.Plans.DistinctBy(p => p.Code).Count() != sheet.Plans.Length)
            return Results.Json(new { dependency = "catalogue", reason = "invalid_contract" }, statusCode: 502);

        var reason = CheckCounts(sheet, seats);
        var counts = reason == "ok" ? seats.Data!.Counts.ToDictionary(c => c.Code, c => c.Seats) : null;
        Row[] rows = sheet.Plans.Select(p =>
        {
            int? count = counts?[p.Code];
            return new Row(p.Code, p.Label, p.MonthlyHalalas, count, (long)p.MonthlyHalalas * count);
        }).ToArray();

        // LINQ Sum on a sequence of nulls would silently report zero.
        return Results.Ok(new
        {
            groupId = id,
            sheet.Name,
            sheet.Revision,
            coverage = counts is null ? "partial" : "complete",
            enrollment = reason,
            currency = "SAR",
            rows,
            totalSeats = counts is null ? (int?)null : counts.Values.Sum(),
            totalHalalas = counts is null ? (long?)null : rows.Sum(row => row.TotalHalalas)
        });
    }

    private static string CheckCounts(RateSheet sheet, Read<Census> seats)
    {
        var census = seats.Data;
        if (census is null) return seats.Status;
        if (census.GroupId != sheet.GroupId || census.RateRevision <= 0) return "invalid_contract";
        if (census.RateRevision != sheet.Revision) return "revision_conflict";
        if (census.Counts is null || census.Counts.Length != sheet.Plans.Length) return "invalid_contract";
        var expected = sheet.Plans.Select(p => p.Code).ToHashSet();
        foreach (var c in census.Counts)
            if (c is null || c.Seats is < 0 or > 1_000_000 || !expected.Remove(c.Code))
                return "invalid_contract";
        return "ok";
    }
}
