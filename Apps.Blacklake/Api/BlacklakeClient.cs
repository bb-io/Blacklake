using System.Net;
using Apps.Blacklake.Constants;
using Apps.Blacklake.Dto;
using Apps.Blacklake.Helpers;
using Apps.Blacklake.Models;
using Blackbird.Applications.Sdk.Common.Authentication;
using Blackbird.Applications.Sdk.Common.Exceptions;
using Blackbird.Applications.Sdk.Utils.Extensions.Sdk;
using Blackbird.Applications.Sdk.Utils.RestSharp;
using Newtonsoft.Json;
using Polly;
using Polly.Retry;
using RestSharp;

namespace Apps.Blacklake.Api;

public class BlacklakeClient : BlackBirdRestClient
{
    private const int RetryCount = 3;
    private const int BaseBackoffSeconds = 2;
    private const int MaxBackoffSeconds = 16;

    private static readonly Random Jitter = new();
    private IEnumerable<VariantDto>? Variants;

    private static readonly HashSet<HttpStatusCode> TransientStatusCodes =
    [
        HttpStatusCode.TooManyRequests,
        HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.GatewayTimeout
    ];

    private readonly AsyncRetryPolicy<RestResponse> _retryPolicy = Policy
        .HandleResult<RestResponse>(response => TransientStatusCodes.Contains(response.StatusCode) || response.IsConnectionFailure())
        .WaitAndRetryAsync(RetryCount, (retryAttempt, result, _) => GetRetryDelay(retryAttempt, result.Result),
            (_, _, _, _) => Task.CompletedTask);

    public BlacklakeClient(IEnumerable<AuthenticationCredentialsProvider> creds) : base(new()
    {
        BaseUrl = new Uri(creds.Get(CredsNames.BlacklakeUrl).Value),
        MaxTimeout = 300_000
    })
    {
        this.AddDefaultHeader("X-API-KEY", creds.Get(CredsNames.BlacklakeKey).Value);
    }

    public override async Task<RestResponse> ExecuteWithErrorHandling(RestRequest request)
    {
        var response = await _retryPolicy.ExecuteAsync(() => ExecuteAsync(request));
        if (!response.IsSuccessStatusCode)
            throw ConfigureErrorException(response);

        return response;
    }

    protected override Exception ConfigureErrorException(RestResponse response)
    {
        int status = (int)response.StatusCode;
        string? responseContent = response.Content;
        if (string.IsNullOrWhiteSpace(responseContent))
        {
            return new PluginApplicationException(response.ErrorException is { InnerException: not null } ex
                ? $"{ex.Message} Inner error: {ex.GetBaseException().Message}"
                : response.ErrorMessage ?? "Empty error");
        }
        
        string raw = responseContent.Substring(0, Math.Min(responseContent.Length, 300));
        try
        {
            var error = JsonConvert.DeserializeObject<Error>(responseContent);
            if (error is null)
                return new PluginApplicationException($"Could not deserialize error. Status {status}. Raw: {raw}");
            
            if (error.Errors?.Count > 0)
                return new PluginApplicationException(string.Join(' ', error.Errors.SelectMany(x => x.Value)));

            var message = string.Join(": ", new[] { error.Title, error.Detail }.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (!string.IsNullOrEmpty(message))
                return new PluginApplicationException($"Blacklake returned {status} {message}");
        }
        catch (JsonException) { }

        return new PluginApplicationException($"An unknown error occured. Status {status}. Raw: {raw}");
    }

    private static TimeSpan GetRetryDelay(int retryAttempt, RestResponse response)
    {
        var retryAfter = response.Headers?
            .FirstOrDefault(h => string.Equals(h.Name, "Retry-After", StringComparison.OrdinalIgnoreCase))?
            .Value?.ToString();

        if (int.TryParse(retryAfter, out var seconds) && seconds > 0)
            return TimeSpan.FromSeconds(seconds);

        var backoff = Math.Min(BaseBackoffSeconds * Math.Pow(2, retryAttempt - 1), MaxBackoffSeconds);
        return TimeSpan.FromSeconds(backoff) + TimeSpan.FromMilliseconds(Jitter.Next(0, 500));
    }

    public async Task<IEnumerable<VariantDto>> GetLakeVariants(LakeInput lakeInput)
    {
        if (Variants is not null) return Variants;
        var request = new RestRequest($"/lakes/{lakeInput.LakeId}/variants", Method.Get);
        Variants = await ExecuteWithErrorHandling<IEnumerable<VariantDto>>(request);
        return Variants;
    }

    public async Task<VariantDto?> GetVariantFromCodeOrGuid(LakeInput lakeInput, string? variantCodeOrGuid)
    {
        if (string.IsNullOrWhiteSpace(variantCodeOrGuid)) return null;
        var variants = await GetLakeVariants(lakeInput);

        if (Guid.TryParse(variantCodeOrGuid, out var result))
        {            
            var variant = variants.FirstOrDefault(x => x.Id == variantCodeOrGuid);
            return variant;
        }
        else
        {
            var variant = variants.FirstOrDefault(x => x.AllCodes.Contains(variantCodeOrGuid));
            return variant;
        }                   
    }
}
