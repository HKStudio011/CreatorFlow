using System.ClientModel;
using Microsoft.Extensions.AI;
using CreatorFlow.Core.Workspace;
using OpenAI;

namespace CreatorFlow.Core.Agents;

/// <summary>
/// Builds an <see cref="IChatClient"/> for any local OpenAI-compatible server
/// (Unsloth, LM Studio, Ollama, llama.cpp) from <see cref="AppSettings"/>.
/// The returned client includes the function-invoking loop for tool calling.
/// </summary>
public static class LlmClientFactory
{
    /// <summary>Creates a chat client from the given settings.</summary>
    public static IChatClient Create(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(settings.LlmBaseUrl))
            throw new ArgumentException("llmBaseUrl must be configured before using the agent.", nameof(settings));

        Uri endpoint;
        try
        {
            endpoint = new Uri(settings.LlmBaseUrl);
        }
        catch (UriFormatException ex)
        {
            throw new ArgumentException(
                $"llmBaseUrl '{settings.LlmBaseUrl}' is not a valid URL (expected e.g. http://localhost:1234/v1).",
                nameof(settings),
                ex);
        }

        // Local servers without auth (Ollama/LM Studio) still need a non-empty credential.
        var credential = new ApiKeyCredential(string.IsNullOrWhiteSpace(settings.LlmApiKey) ? "not-needed" : settings.LlmApiKey);
        var options = new OpenAIClientOptions { Endpoint = new Uri(settings.LlmBaseUrl) };

        if (string.IsNullOrWhiteSpace(settings.LlmApiKey))
        {
            // No API key configured: do not send any Authorization header at all
            // (some local servers reject a fake one).
            options.Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(
                new HttpClient(new StripAuthorizationHandler()));
        }

        var openAi = new OpenAIClient(credential, options);
        var chatClient = openAi.GetChatClient(settings.LlmModel).AsIChatClient();

        // Wrap with the function-invoking loop so AIFunction tools are executed
        // when the model requests them.
        return new FunctionInvokingChatClient(chatClient);
    }

    /// <summary>Removes the Authorization header for keyless local servers.</summary>
    private sealed class StripAuthorizationHandler : DelegatingHandler
    {
        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Remove("Authorization");
            return base.SendAsync(request, cancellationToken);
        }
    }
}
