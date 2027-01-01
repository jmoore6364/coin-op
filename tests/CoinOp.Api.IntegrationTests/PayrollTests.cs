using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using CoinOp.Payroll;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace CoinOp.Api.IntegrationTests;

// Payroll (#43): pay runs per entity, by hand or from a CSV export read through a column mapping. Made-up labels, figures and
// column layout only. The "SSNs", "EINs" and account numbers below are invented, only shaped like real ones, to prove that
// the columns the mapping does not name are never stored.
[Collection(ApiCollection.Name)]
public sealed class PayrollTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private static readonly Guid NotOnAccount = Guid.Parse("00000000-0000-0000-0000-0000000000ff");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    /// <summary>Letters only, so a label with it never looks like a number.</summary>
    private static string Tag() => new([.. Guid.NewGuid().ToString("N")[..8].Select(c => (char)('a' + c % 26))]);

    private static PayRunDetails Run(string label, DateOnly pay, long gross = 500_000, long withheld = 110_000, long employer = 38_250,
        long fees = 4_500, long other = 25_000, long? net = null) =>
        new(pay, pay.AddDays(-14), pay, label, gross, withheld, employer, fees, other, net ?? gross - withheld - other);

    private async Task<PayRunResponse> Create(Guid entityId, PayRunDetails details)
    {
        var response = await _client.PostAsJsonAsync($"/api/payroll/pay-runs?entityId={entityId}", details, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<PayRunResponse>(Ct))!;
    }

    private Task<List<PayRunResponse>?> List(Guid entityId, int? year = null) =>
        _client.GetFromJsonAsync<List<PayRunResponse>>($"/api/payroll/pay-runs?entityId={entityId}{(year is { } y ? $"&year={y}" : "")}", Ct);

    private Task<HttpResponseMessage> Preview(Guid entityId, string content, PayrollCsvMapping? mapping) =>
        _client.PostAsJsonAsync($"/api/payroll/imports/preview?entityId={entityId}", new PayrollImportRequest(content, mapping), Ct);

    private Task<HttpResponseMessage> Import(Guid entityId, string content, PayrollCsvMapping? mapping) =>
        _client.PostAsJsonAsync($"/api/payroll/imports?entityId={entityId}", new PayrollImportRequest(content, mapping), Ct);

    private static string Csv(params string[] rows) => PayrollCsvTests.SampleHeader + "\n" + string.Join("\n", rows) + "\n";

    private static string Row(string pay, string label, string gross, string net, string ssn = "900-11-2222", string account = "000111222333") =>
        $"{pay},{label},{ssn},{pay},{pay},{gross},100.00,76.50,10.00,0,{net},{account},011000015,1 Sample St";

    [Fact]
    public async Task Records_pay_runs_by_hand_per_entity_and_edits_and_deletes_them()
    {
        var label = $"Owner {Tag()}";
        var business = await Create(Business, Run($"  {label} ", new DateOnly(2030, 1, 15)));
        var personal = await Create(Personal, Run(label, new DateOnly(2030, 1, 15)));

        business.EmployeeLabel.ShouldBe(label);
        business.EntityId.ShouldBe(Business);
        business.Source.ShouldBe(PayRunSource.Manual);
        business.NetCents.ShouldBe(365_000);
        business.ExpectedNetCents.ShouldBe(365_000);
        business.NetMismatch.ShouldBeFalse();
        business.TotalCostCents.ShouldBe(500_000 + 38_250 + 4_500);

        var list = (await List(Business, 2030))!;
        list.ShouldContain(r => r.Id == business.Id);
        list.ShouldNotContain(r => r.Id == personal.Id);
        (await List(Business, 2029))!.ShouldNotContain(r => r.Id == business.Id);
        (await List(Business))!.ShouldContain(r => r.Id == business.Id);

        var response = await _client.PutAsJsonAsync($"/api/payroll/pay-runs/{business.Id}?entityId={Business}",
            Run(label, new DateOnly(2030, 1, 16), gross: 600_000, net: 1), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var edited = (await response.Content.ReadFromJsonAsync<PayRunResponse>(Ct))!;
        edited.PayDate.ShouldBe(new DateOnly(2030, 1, 16));
        edited.GrossCents.ShouldBe(600_000);
        // Net pay that does not add up is saved, with a warning.
        edited.NetMismatch.ShouldBeTrue();
        edited.ExpectedNetCents.ShouldBe(600_000 - 110_000 - 25_000);

        (await _client.GetFromJsonAsync<PayRunResponse>($"/api/payroll/pay-runs/{business.Id}?entityId={Business}", Ct))!.GrossCents.ShouldBe(600_000);
        (await _client.DeleteAsync($"/api/payroll/pay-runs/{business.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await _client.GetAsync($"/api/payroll/pay-runs/{business.Id}?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.DeleteAsync($"/api/payroll/pay-runs/{personal.Id}?entityId={Personal}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Refuses_bad_figures_and_a_label_that_looks_like_an_id_number()
    {
        async Task<IEnumerable<string>> Refused(PayRunDetails d)
        {
            var response = await _client.PostAsJsonAsync($"/api/payroll/pay-runs?entityId={Business}", d, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            return (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys;
        }

        var pay = new DateOnly(2030, 2, 15);
        (await Refused(Run("900-12-3456", pay))).ShouldBe(["employeeLabel"]);
        (await Refused(Run(" ", pay))).ShouldBe(["employeeLabel"]);
        (await Refused(Run("Owner", pay, gross: -1, net: 0))).ShouldBe(["grossCents"]);
        (await Refused(Run("Owner", pay, fees: -1))).ShouldBe(["feesCents"]);
        (await Refused(Run("Owner", pay) with { PeriodEnd = pay.AddDays(-30) })).ShouldBe(["periodEnd"]);
        (await List(Business, 2030))!.ShouldNotContain(r => r.PayDate == pay);
    }

    [Fact]
    public async Task One_pay_run_per_pay_date_employee_and_gross()
    {
        var label = $"Owner {Tag()}";
        var pay = new DateOnly(2030, 3, 15);
        var first = await Create(Business, Run(label, pay));
        var other = await Create(Business, Run(label, pay, gross: 400_000));

        var again = await _client.PostAsJsonAsync($"/api/payroll/pay-runs?entityId={Business}", Run(label.ToUpperInvariant(), pay, net: 1), Ct);
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title.ShouldBe("A pay run with that pay date, employee and gross pay is already recorded.");
        (await _client.PutAsJsonAsync($"/api/payroll/pay-runs/{other.Id}?entityId={Business}", Run(label, pay), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Conflict);
        // A pay run keeps its own key through an edit, and another entity may have the same one.
        (await _client.PutAsJsonAsync($"/api/payroll/pay-runs/{first.Id}?entityId={Business}", Run(label, pay, fees: 1), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var personal = await Create(Personal, Run(label, pay));

        // Saves at the same moment still record it once.
        var concurrent = Run($"Owner {Tag()}", pay);
        var responses = await Task.WhenAll(Enumerable.Range(1, 5).Select(_ =>
            _client.PostAsJsonAsync($"/api/payroll/pay-runs?entityId={Business}", concurrent, Ct)));
        responses.Count(r => r.StatusCode == HttpStatusCode.Created).ShouldBe(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).ShouldBe(4);

        foreach (var r in (await List(Business, 2030))!.Where(r => r.PayDate == pay))
            await _client.DeleteAsync($"/api/payroll/pay-runs/{r.Id}?entityId={Business}", Ct);
        await _client.DeleteAsync($"/api/payroll/pay-runs/{personal.Id}?entityId={Personal}", Ct);
    }

    [Fact]
    public async Task Totals_are_per_month_and_year_for_the_entity_only()
    {
        var label = $"Owner {Tag()}";
        await Create(Business, Run(label, new DateOnly(2033, 1, 15)));
        await Create(Business, Run(label, new DateOnly(2033, 1, 31), gross: 100_000, withheld: 20_000, employer: 7_650, fees: 0, other: 0));
        await Create(Business, Run(label, new DateOnly(2033, 4, 15)));
        await Create(Business, Run(label, new DateOnly(2032, 12, 31)));
        await Create(Personal, Run(label, new DateOnly(2033, 1, 15), gross: 999_900));

        var totals = (await _client.GetFromJsonAsync<PayrollTotals>($"/api/payroll/totals?entityId={Business}&year=2033", Ct))!;

        totals.Year.ShouldBe(2033);
        totals.Years.ShouldContain(2033);
        totals.Years.ShouldContain(2032);
        totals.Months.Select(m => m.Month).ShouldBe(["2033-01", "2033-04"]);
        totals.Months[0].PayRuns.ShouldBe(2);
        totals.Months[0].GrossCents.ShouldBe(600_000);
        totals.Months[0].NetCents.ShouldBe(365_000 + 80_000);
        totals.Months[0].TotalCostCents.ShouldBe(600_000 + 45_900 + 4_500);
        totals.YearTotal.PayRuns.ShouldBe(3);
        totals.YearTotal.GrossCents.ShouldBe(1_100_000);

        var personal = (await _client.GetFromJsonAsync<PayrollTotals>($"/api/payroll/totals?entityId={Personal}&year=2033", Ct))!;
        personal.YearTotal.GrossCents.ShouldBe(999_900);

        // Without a year, this year's.
        (await _client.GetFromJsonAsync<PayrollTotals>($"/api/payroll/totals?entityId={Business}", Ct))!.Year.ShouldBe(factory.Clock.Today.Year);
    }

    [Fact]
    public async Task Imports_an_export_through_the_mapping_and_skips_what_is_recorded_on_a_reimport()
    {
        var label = $"Owner {Tag()}";
        var two = $"Sample Employee {Tag()}";
        // Entered by hand first: the import must not record it twice.
        await Create(Business, Run(two, new DateOnly(2034, 1, 31), gross: 100_000, withheld: 10_000, other: 0));
        var csv = Csv(
            Row("1/15/2034", label, "\"5,000.00\"", "4900.00"),
            Row("1/15/2034", label, "5000", "4900"), // the same pay run twice in the file
            Row("1/31/2034", two, "1000", "900"),
            Row("2/15/2034", label, "5000", "4000"), // net does not add up: a warning only
            Row("2/30/2034", label, "5000", "4900")); // no such day

        var response = await Preview(Business, csv, PayrollCsvTests.SampleMapping);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var preview = (await response.Content.ReadFromJsonAsync<PayrollImportPreview>(Ct))!;
        preview.Rows.Select(r => r.Status).ShouldBe([
            PayrollPreviewStatus.New, PayrollPreviewStatus.DuplicateInFile, PayrollPreviewStatus.AlreadyRecorded, PayrollPreviewStatus.New,
        ]);
        preview.NewCount.ShouldBe(2);
        preview.AlreadyRecordedCount.ShouldBe(1);
        preview.DuplicateInFileCount.ShouldBe(1);
        preview.Rows[0].Run.GrossCents.ShouldBe(500_000);
        preview.Rows[0].NetMismatch.ShouldBeFalse();
        preview.Rows[3].NetMismatch.ShouldBeTrue();
        preview.Rows[3].ExpectedNetCents.ShouldBe(490_000);
        preview.Problems.ShouldBe([new PayrollRowProblem(6, "Line 6: the pay date does not match M/d/yyyy.")]);
        preview.Columns.Where(c => c.MappedTo is null).Select(c => c.Header).ShouldBe(["SSN", "Bank Account", "Routing Number", "Home Address"]);
        // A preview saves nothing.
        (await List(Business, 2034))!.Count(r => r.EmployeeLabel == label).ShouldBe(0);

        response = await Import(Business, csv, PayrollCsvTests.SampleMapping);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await response.Content.ReadFromJsonAsync<PayrollImportResult>(Ct)).ShouldBe(new PayrollImportResult(2, 1, 1, 1));

        var imported = (await List(Business, 2034))!.Where(r => r.EmployeeLabel == label).ToList();
        imported.Select(r => r.PayDate).ShouldBe([new DateOnly(2034, 2, 15), new DateOnly(2034, 1, 15)]);
        imported.ShouldAllBe(r => r.Source == PayRunSource.Import);
        imported[0].NetMismatch.ShouldBeTrue();
        imported[1].EmployeeTaxesCents.ShouldBe(10_000);
        imported[1].EmployerTaxesCents.ShouldBe(7_650);
        imported[1].FeesCents.ShouldBe(1_000);
        (await List(Personal, 2034))!.ShouldNotContain(r => r.EmployeeLabel == label);

        // Again: everything is recorded already, the repeated row too.
        response = await Import(Business, csv, PayrollCsvTests.SampleMapping);
        (await response.Content.ReadFromJsonAsync<PayrollImportResult>(Ct)).ShouldBe(new PayrollImportResult(0, 4, 0, 1));
        (await List(Business, 2034))!.Count(r => r.EmployeeLabel == label).ShouldBe(2);

        // The mapping is kept for the entity's next import; the other entity still has the default.
        var saved = (await _client.GetFromJsonAsync<PayrollImportSettingsResponse>($"/api/payroll/imports/settings?entityId={Business}", Ct))!;
        saved.Saved.ShouldBeTrue();
        saved.Mapping.ShouldBe(PayrollCsvTests.SampleMapping);
        var other = (await _client.GetFromJsonAsync<PayrollImportSettingsResponse>($"/api/payroll/imports/settings?entityId={Personal}", Ct))!;
        other.Saved.ShouldBeFalse();
        other.Mapping.ShouldBe(PayrollCsvMapping.Default);
    }

    [Fact]
    public async Task Refuses_an_import_without_a_mapping_or_without_readable_rows()
    {
        async Task<IEnumerable<string>> Refused(HttpResponseMessage response)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            return (await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct))!.Errors.Keys;
        }

        var csv = Csv(Row("1/15/2035", "Owner", "5000", "4900"));
        (await Refused(await Preview(Business, csv, null))).ShouldBe(["mapping"]);
        (await Refused(await Import(Business, "", PayrollCsvTests.SampleMapping))).ShouldBe(["content"]);
        (await Refused(await Import(Business, csv, PayrollCsvTests.SampleMapping with { NetColumn = "" }))).ShouldBe(["mapping.netColumn"]);
        (await Refused(await Import(Business, new string('x', 2_000_001), PayrollCsvTests.SampleMapping))).ShouldBe(["content"]);
        (await Refused(await Import(Business, csv, PayrollCsvTests.SampleMapping with { GrossColumn = "Nope" }))).ShouldBe(["content"]);
        (await List(Business, 2035))!.ShouldBeEmpty();
    }

    /// <summary>
    /// The heart of the privacy rule: an export with SSN-like, EIN-like, bank account and routing number columns is imported,
    /// and none of those values is anywhere in the database afterwards (in any schema), nor in any answer the API gave.
    /// </summary>
    [Fact]
    public async Task Values_in_columns_the_mapping_does_not_name_are_never_stored()
    {
        var random = new Random();
        var ssn = $"9{random.Next(10, 99)}-{random.Next(10, 99)}-{random.Next(1000, 9999)}";
        var ein = $"{random.Next(10, 99)}-{random.Next(1_000_000, 9_999_999)}";
        var account = random.NextInt64(100_000_000_000, 999_999_999_999).ToString();
        var routing = random.Next(100_000_000, 999_999_999).ToString();
        var street = $"{Tag()} Sample Street";
        var label = $"Owner {Tag()}";
        var header = "Check Date,Worker,SSN,Employer EIN,Period Begin,Period End,Gross,EE Taxes,ER Taxes,Service Fee,Deductions,Net,Bank Account,Routing Number,Home Address";
        var csv = header + "\n" +
                  $"1/15/2036,{label},{ssn},{ein},1/1/2036,1/15/2036,5000,1100,382.50,45,250,3650,{account},{routing},\"{street}\"\n" +
                  // An ID number put where the employee label goes is refused, not stored.
                  $"1/31/2036,{ssn},{ssn},{ein},1/16/2036,1/31/2036,5000,1100,382.50,45,250,3650,{account},{routing},\"{street}\"\n";

        var answers = new List<string>();
        var preview = await Preview(Business, csv, PayrollCsvTests.SampleMapping);
        answers.Add(await preview.Content.ReadAsStringAsync(Ct));
        var import = await Import(Business, csv, PayrollCsvTests.SampleMapping);
        import.StatusCode.ShouldBe(HttpStatusCode.OK);
        answers.Add(await import.Content.ReadAsStringAsync(Ct));
        answers.Add(await _client.GetStringAsync($"/api/payroll/pay-runs?entityId={Business}&year=2036", Ct));
        answers.Add(await _client.GetStringAsync($"/api/payroll/imports/settings?entityId={Business}", Ct));
        answers.Add(await _client.GetStringAsync($"/api/payroll/totals?entityId={Business}&year=2036", Ct));

        var runs = (await List(Business, 2036))!;
        runs.Single().EmployeeLabel.ShouldBe(label);

        var secrets = new[] { ssn, ssn.Replace("-", ""), ein, ein.Replace("-", ""), account, routing, street };
        foreach (var answer in answers)
            foreach (var secret in secrets)
                answer.ShouldNotContain(secret);

        var stored = await EveryRowInTheDatabase();
        stored.ShouldContain(s => s.Contains(label), "the check reads the payroll tables");
        foreach (var secret in secrets)
            stored.ShouldNotContain(s => s.Contains(secret), $"a value of an unmapped column ({secret.Length} characters) was stored");
    }

    /// <summary>Every row of every table in every schema of the app's database, as text.</summary>
    private async Task<List<string>> EveryRowInTheDatabase()
    {
        var rows = new List<string>();
        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("ConnectionStrings__coinopdb"));
        await connection.OpenAsync(Ct);
        var tables = new List<(string Schema, string Name)>();
        await using (var list = new NpgsqlCommand(
                         "select table_schema, table_name from information_schema.tables where table_type = 'BASE TABLE' and table_schema not in ('pg_catalog', 'information_schema')",
                         connection))
        await using (var reader = await list.ExecuteReaderAsync(Ct))
            while (await reader.ReadAsync(Ct)) tables.Add((reader.GetString(0), reader.GetString(1)));

        tables.ShouldContain(t => t.Schema == "payroll" && t.Name == "mt_doc_payrun");
        foreach (var (schema, name) in tables)
        {
            await using var select = new NpgsqlCommand($"select t::text from \"{schema}\".\"{name}\" t", connection);
            await using var reader = await select.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct)) rows.Add(reader.GetString(0));
        }
        return rows;
    }

    [Fact]
    public async Task An_entity_not_on_the_account_is_forbidden()
    {
        var run = await Create(Business, Run($"Owner {Tag()}", new DateOnly(2037, 1, 15)));
        var details = Run("Owner", new DateOnly(2037, 2, 15));
        var csv = Csv(Row("1/15/2037", "Owner", "5000", "4900"));

        (await _client.GetAsync($"/api/payroll/pay-runs?entityId={NotOnAccount}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PostAsJsonAsync($"/api/payroll/pay-runs?entityId={NotOnAccount}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/payroll/pay-runs/{run.Id}?entityId={NotOnAccount}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.PutAsJsonAsync($"/api/payroll/pay-runs/{run.Id}?entityId={NotOnAccount}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.DeleteAsync($"/api/payroll/pay-runs/{run.Id}?entityId={NotOnAccount}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/payroll/totals?entityId={NotOnAccount}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/payroll/income?entityId={NotOnAccount}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/payroll/imports/settings?entityId={NotOnAccount}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Preview(NotOnAccount, csv, PayrollCsvTests.SampleMapping)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Import(NotOnAccount, csv, PayrollCsvTests.SampleMapping)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await _client.GetFromJsonAsync<PayRunResponse>($"/api/payroll/pay-runs/{run.Id}?entityId={Business}", Ct))!.PayDate.ShouldBe(new DateOnly(2037, 1, 15));
        (await List(Business, 2037))!.Count.ShouldBe(1);
    }

    [Fact]
    public async Task An_unknown_pay_run_or_another_entitys_is_not_found()
    {
        var run = await Create(Business, Run($"Owner {Tag()}", new DateOnly(2038, 1, 15)));
        var details = Run("Owner", new DateOnly(2038, 2, 15));

        foreach (var (id, entity) in new[] { (Guid.NewGuid(), Business), (run.Id, Personal) })
        {
            (await _client.GetAsync($"/api/payroll/pay-runs/{id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.PutAsJsonAsync($"/api/payroll/pay-runs/{id}?entityId={entity}", details, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await _client.DeleteAsync($"/api/payroll/pay-runs/{id}?entityId={entity}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        (await _client.GetFromJsonAsync<PayRunResponse>($"/api/payroll/pay-runs/{run.Id}?entityId={Business}", Ct))!.PayDate.ShouldBe(new DateOnly(2038, 1, 15));
    }

    /// <summary>
    /// Payroll keeps to its own schema, like Clients and Deadlines: everything its store maps is in "payroll", and every SQL
    /// statement its sessions send while the routes run names no other schema.
    /// </summary>
    [Fact]
    public async Task Payroll_only_touches_its_own_schema()
    {
        var store = factory.Services.GetRequiredService<IPayrollStore>();
        store.Options.DatabaseSchemaName.ShouldBe("payroll");
        var tables = store.Storage.Database.AllObjects().Select(o => o.Identifier.Schema).Distinct().ToList();
        tables.ShouldNotBeEmpty();
        tables.ShouldAllBe(s => s == "payroll");

        var capture = new SqlCapture();
        var options = store.Options.ShouldBeOfType<StoreOptions>();
        var original = options.Logger();
        options.Logger(capture);
        try
        {
            var label = $"Owner {Tag()}";
            var run = await Create(Business, Run(label, new DateOnly(2039, 1, 15)));
            (await List(Business, 2039))!.ShouldNotBeEmpty();
            (await _client.GetAsync($"/api/payroll/pay-runs/{run.Id}?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            (await _client.PutAsJsonAsync($"/api/payroll/pay-runs/{run.Id}?entityId={Business}", Run(label, new DateOnly(2039, 1, 16)), Ct)).EnsureSuccessStatusCode();
            (await _client.GetAsync($"/api/payroll/totals?entityId={Business}&year=2039", Ct)).EnsureSuccessStatusCode();
            (await _client.GetAsync($"/api/payroll/income?entityId={Business}&year=2039", Ct)).EnsureSuccessStatusCode();
            var csv = Csv(Row("2/15/2039", label, "5000", "4900"));
            (await Preview(Business, csv, PayrollCsvTests.SampleMapping)).EnsureSuccessStatusCode();
            (await Import(Business, csv, PayrollCsvTests.SampleMapping)).EnsureSuccessStatusCode();
            (await _client.GetAsync($"/api/payroll/imports/settings?entityId={Business}", Ct)).EnsureSuccessStatusCode();
            (await _client.DeleteAsync($"/api/payroll/pay-runs/{run.Id}?entityId={Business}", Ct)).EnsureSuccessStatusCode();
        }
        finally
        {
            options.Logger(original);
        }

        var statements = capture.Statements;
        statements.ShouldContain(s => s.Contains("payroll.mt_doc_payrun"));
        statements.ShouldContain(s => s.Contains("payroll.mt_doc_payrollimportsettings") || s.Contains("payroll.mt_upsert_payrollimportsettings"));
        statements.ShouldContain(s => s.Contains("payroll.mt_doc_contractincome"));
        var schemas = statements.SelectMany(s => MartenObject.Matches(s).Select(m => m.Groups["schema"].Value.ToLowerInvariant()))
            .Distinct().ToList();
        schemas.ShouldBe(["payroll"], "Payroll sent: " + string.Join(" | ", statements));
        foreach (var other in new[] { "documents", "subscriptions", "ledger", "deadlines", "clients", "coinop", "wolverine", "public" })
            statements.ShouldNotContain(s => Regex.IsMatch(s, $@"(?<![\w.]){other}\s*\.", RegexOptions.IgnoreCase), $"a statement names {other}.*");
    }

    private static readonly Regex MartenObject =
        new(@"(?<![\w.])""?(?<schema>[a-z_][a-z0-9_]*)""?\.""?mt_((doc|upsert|insert|update|overwrite)_[a-z0-9_]+|events|streams)\b",
            RegexOptions.IgnoreCase);
}
