namespace ODataApi.FunctionApp.Contract;

public sealed record ODataApiError(string Code, string Message, string CorrelationId);
