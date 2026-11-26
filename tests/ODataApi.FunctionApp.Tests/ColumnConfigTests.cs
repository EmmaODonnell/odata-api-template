using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ODataApi.FunctionApp.Services.OData;
using Xunit;
using ODataApi.FunctionApp.Config;
using ODataApi.FunctionApp.Mapping;

namespace ODataApi.FunctionApp.Tests;

/// <summary>
/// column-config.json: <c>Select</c> maps contract fields to Dataverse columns, $select/$expand are derived from it, and each Dataverse row
/// is converted into the contract's item (<see cref="MapODataToContract"/>). A contract change the config doesn't follow
/// stops the host.
/// </summary>
public sealed class ColumnConfigTests
{

    [Fact]
    public void Shipped_listContacts_row_becomes_the_contract_item()
    {
        var mapper = ShippedMapper("listContacts");

        var item = mapper(Row("""
            {
              "contactid": "c22ec3b7-7d6f-4b16-8037-3f5ff67d1cbc",
              "firstname": "Sample",
              "lastname": "Manager",
              "emailaddress1": "manager@example.com",
              "telephone1": null,
              "parentcustomerid_account": { "accountid": "43c90f66-67e0-4e90-b274-1a7727742866", "accountnumber": "ACC-001", "name": "Harbour City Legal" }
            }
            """));

        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""
                {
                  "contactId": "c22ec3b7-7d6f-4b16-8037-3f5ff67d1cbc",
                  "email": "manager@example.com",
                  "firstName": "Sample",
                  "lastName": "Manager",
                  "account": { "accountId": "43c90f66-67e0-4e90-b274-1a7727742866", "accountNumber": "ACC-001", "name": "Harbour City Legal" }
                }
                """),
            item), item.ToJsonString());
    }

    [Theory]
    [InlineData("""{ "contactid": "c1", "parentcustomerid_account": { "accountid": "a", "accountnumber": "n", "name": "x" } }""", "lastName")]
    public void A_required_field_missing_from_dataverse_is_a_json_exception(string row, string field)
    {
        var exception = Assert.Throws<JsonException>(() => ShippedMapper("listContacts")(Row(row)));

        Assert.Contains($"'{field}'", exception.Message);
    }

    [Fact]
    public void An_optional_object_dataverse_returns_empty_is_left_out_but_a_half_filled_one_fails()
    {
        var shape = new ContractObjectShape(
        [
            new("id", true, "string", null, false),
            new("address", false, "object", new ContractObjectShape(
            [
                new("city", true, "string", null, false),
                new("street", false, "string", null, false)
            ]), false)
        ]);
        var columns = new OperationConfig
        {
            OData = new()
            {
                Response = new()
                {
                    Select = new()
                    {
                        ["id"] = "id",
                        ["address.city"] = "loc/city",
                        ["address.street"] = "loc/street"
                    }
                }
            },
            Contract = new() { Response = new() { Item = shape } }
        };
        Func<JsonElement, JsonObject> mapper = row => MapODataToContract.Response(columns, row);

        Assert.Equal("""{"id":"1"}""", mapper(Row("""{ "id": "1", "loc": null }""")).ToJsonString());
        Assert.Contains("'address.city'", Assert.Throws<JsonException>(() => mapper(Row("""{ "id": "1", "loc": { "street": "Main St" } }"""))).Message);
    }

    [Fact]
    public void A_dataverse_value_of_the_wrong_type_is_a_json_exception_without_the_value()
    {
        var exception = Assert.Throws<JsonException>(() => ShippedMapper("listContacts")(Row(
            """{ "contactid": "c1", "lastname": 12345, "parentcustomerid_account": { "accountid": "a", "accountnumber": "n", "name": "x" } }""")));

        Assert.DoesNotContain("12345", exception.Message);
    }

    [Theory]
    [InlineData("OData:Response:Unmapped", "", "the contract field 'pronouns' has no mapping")] // contract adds a field the map doesn't know
    [InlineData("OData:Response:Select:nickname", "nickname", "'nickname' is not a field of the contract")] // contract removed a field
    [InlineData("OData:Response:Unmapped:0", "lastName", "is required by the contract")]
    [InlineData("OData:Response:Select:account", "parentcustomerid_account", "is an object in the contract")]
    public void A_map_that_does_not_match_the_contract_stops_the_host(string key, string value, string expected)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => ShippedMapper("listContacts", Change(key, value)));

        Assert.Contains(expected, exception.Message);
    }

    [Fact]
    public void A_hand_written_expand_is_a_config_error()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ShippedConfig.Load(("ServiceConfig:Operations:listContacts:Expand", "parentcustomerid_account($select=name)")));

        Assert.Contains("'Expand'", exception.Message); // $expand is derived from Select: not a key
    }

    [Fact]
    public void The_shipped_services_build_every_field_mapped_operation_against_the_contract()
    {
        using var services = ShippedConfig.Services();
        var config = services.GetRequiredService<ServiceConfig>();

        Assert.Equal(3, config.ServiceOperations.Count());
        Assert.All(config.ServiceOperations.Select(pair => pair.Value), operation =>
        {
            var (select, _) = SelectAndExpand(operation);
            Assert.Equal(select.Count, select.Distinct().Count());
        });
    }

    private static (IReadOnlyList<string> Select, string? Expand) SelectAndExpand(OperationConfig operation) =>
        ODataQueryBuilder.SplitColumnPaths(ODataQueryBuilder.ColumnPaths(operation.OData));

    // Order = the contract field names in column-config.json, sorted (IConfiguration sorts keys). Dataverse doesn't care about the order.
    [Theory]
    [InlineData("listAccounts",
        "accountid,accountnumber,address1_city,address1_country,address1_latitude,address1_longitude,address1_postalcode,address1_stateorprovince,address1_line1,emailaddress1,name,_parentaccountid_value,telephone1,websiteurl",
        null)]
    [InlineData("listContacts",
        "contactid,emailaddress1,firstname,jobtitle,lastname,telephone1",
        "parentcustomerid_account($select=accountid,accountnumber,name)")]
    [InlineData("listTasks",
        "createdon,description,scheduledend,_ownerid_value,prioritycode,_regardingobjectid_value,statecode,subject,activityid,modifiedon",
        "owninguser($select=fullname,systemuserid)")]
    public void Each_shipped_map_asks_dataverse_for_exactly_its_mapped_fields(string operationId, string select, string? expand)
    {
        var columns = ShippedConfig.Load().Operations[operationId];

        var (selected, expanded) = SelectAndExpand(columns);
        Assert.Equal(select, string.Join(",", selected));
        Assert.Equal(expand, expanded);
    }

    [Fact]
    public void Shipped_listContacts_nests_the_parent_account()
    {
        var item = ShippedMapper("listContacts")(Row("""
            {
              "contactid": "c1", "firstname": "Ana", "lastname": "Ngata", "emailaddress1": "ana@example.com", "telephone1": null, "jobtitle": null,
              "parentcustomerid_account": { "accountid": "acc", "accountnumber": "C-001", "name": "Harbour City Legal" }
            }
            """));

        AssertJson("""
            {
              "contactId": "c1", "email": "ana@example.com", "firstName": "Ana", "lastName": "Ngata",
              "account": { "accountId": "acc", "accountNumber": "C-001", "name": "Harbour City Legal" }
            }
            """, item);
    }

    [Fact]
    public void Shipped_listAccounts_derives_the_country_code_from_the_country_name()
    {
        const string Account = """
            "accountid": "acc", "accountnumber": "C-001", "name": "Harbour City Legal", "_parentaccountid_value": null,
            "address1_line1": "1 Main St", "address1_city": "Springfield"
            """;
        var mapper = ShippedMapper("listAccounts");

        var item = mapper(Row($$"""{ {{Account}}, "address1_country": "United States" }"""));

        AssertJson("""
            {
              "accountId": "acc", "accountNumber": "C-001", "name": "Harbour City Legal",
              "address": { "city": "Springfield", "country": "United States", "countryCode": "US", "street": "1 Main St" }
            }
            """, item);
        AssertJson("""
            {
              "accountId": "acc", "accountNumber": "C-001", "name": "Harbour City Legal",
              "address": { "city": "Springfield", "street": "1 Main St" }
            }
            """, mapper(Row($$"""{ {{Account}}, "address1_country": null }""")));
    }

    [Fact]
    public void Shipped_listTasks_translates_choice_codes_defaults_the_description_and_falls_back_to_the_owner_id()
    {
        const string Task = """
            "activityid": "t1", "subject": "Call back", "statecode": 2, "prioritycode": 2, "description": null,
            "createdon": "2026-11-17T01:02:03Z", "_ownerid_value": "u1", "owninguser": null
            """;
        var mapper = ShippedMapper("listTasks");

        var item = mapper(Row($"{{ {Task} }}"));

        AssertJson("""
            {
              "taskId": "t1", "subject": "Call back", "state": "closed", "priority": "high",
              "description": "", "createdAt": "2026-11-17T01:02:03Z", "owner": { "ownerId": "u1" }
            }
            """, item);
        Assert.Contains("'priority'", Assert.Throws<JsonException>(() => mapper(Row($"{{ {Task.Replace("\"prioritycode\": 2", "\"prioritycode\": 999")} }}"))).Message);
    }

    [Theory]
    [InlineData("Values:priority:extreme:0", "9", "produces 'extreme', which the contract doesn't allow")]
    [InlineData("OData:Response:LeaveOutIfIncomplete:0", "subject", "must be an optional object")] // subject is a required string
    public void A_value_rule_the_contract_does_not_allow_stops_the_host(string key, string value, string expected)
    {
        Assert.Contains(expected, Assert.Throws<InvalidOperationException>(() => ShippedMapper("listTasks", (key, value))).Message);
    }

    [Fact]
    public void A_transform_on_a_contract_number_stops_the_host()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => ShippedMapper(
            "listAccounts",
            ("OData:Response:Transform:address.latitude", "CountryCode")));

        Assert.Contains("is a contract number, so it can't take Values, a Transform or a Default", exception.Message);
    }

    [Theory]
    [InlineData("OData:Response:Transform:taskId", "Upper", "is not one of CountryCode")]
    [InlineData("Colour", "red", "'Colour'")] // unknown keys are errors
    [InlineData("Values:taskId:a:0", "1", "has Values and a Transform")] // with the Transform below
    public void An_unknown_field_rule_is_a_config_error(string key, string value, string expected)
    {
        var changes = key.StartsWith("Values", StringComparison.Ordinal)
            ? new[] { ($"ServiceConfig:Operations:listTasks:{key}", (string?)value), ("ServiceConfig:Operations:listTasks:OData:Response:Transform:taskId", "CountryCode") }
            : [($"ServiceConfig:Operations:listTasks:{key}", value)];
        var exception = Assert.Throws<InvalidOperationException>(() => ShippedConfig.Load(changes));

        Assert.Contains(expected, exception.Message);
    }

    private static void AssertJson(string expected, JsonObject actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual.ToJsonString());

    private static JsonElement Row(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // The shipped config for one operation (with changes), as a row → contract item function.
    private static Func<JsonElement, JsonObject> ShippedMapper(string operationId, params (string Key, string? Value)[] changes)
    {
        var columns = ShippedConfig.Load(changes.Select(change => ($"ServiceConfig:Operations:{operationId}:{change.Key}", change.Value)).ToArray());
        return row => MapODataToContract.Response(columns.Operations[operationId], row);
    }

    // "OData:Response:Unmapped" = empty the list (listContacts' only entry is role); anything else sets that one key.
    private static (string Key, string? Value)[] Change(string key, string value) =>
        key == "OData:Response:Unmapped" ? [("OData:Response:Unmapped:0", null)] : [(key, value)];
}
