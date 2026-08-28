using DBPilot.Application.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;

namespace DBPilot.AI.Services;

public interface IAiChatClientFactory
{
    IChatClient Create(AiAssistantSettings settings);
}

public sealed class OpenAiCompatibleChatClientFactory : IAiChatClientFactory
{
    public IChatClient Create(AiAssistantSettings settings)
    {
        AiAssistantSettingsValidator.Validate(settings);

        var apiKey = string.IsNullOrWhiteSpace(settings.ApiKey)
            ? IsLoopback(settings.Endpoint) ? "ollama" : throw new InvalidOperationException(
                "Configure una API key para el proveedor remoto.")
            : settings.ApiKey;

        OpenAI.Chat.ChatClient providerClient;
        var clientOptions = new OpenAIClientOptions
        {
            // El límite de DBPilot se controla con CancellationToken. El transporte debe
            // vencer después para no producir el Retry failed / 00:01:40 del SDK.
            NetworkTimeout = TimeSpan.FromSeconds(Math.Max(30, settings.TimeoutSeconds + 15))
        };
        if (string.IsNullOrWhiteSpace(settings.Endpoint))
        {
            providerClient = new OpenAI.Chat.ChatClient(
                settings.Model,
                new ApiKeyCredential(apiKey),
                clientOptions);
        }
        else
        {
            clientOptions.Endpoint = new Uri(settings.Endpoint, UriKind.Absolute);
            providerClient = new OpenAI.Chat.ChatClient(
                settings.Model,
                new ApiKeyCredential(apiKey),
                clientOptions);
        }

        return providerClient.AsIChatClient();
    }

    private static bool IsLoopback(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.IsLoopback;
}
