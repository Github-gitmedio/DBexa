namespace DBPilot.Domain.Interfaces;

public interface IAutoCompleteService
{
    Task<IEnumerable<string>> GetSuggestionsAsync(string partialText, int caretPosition, Guid connectionId, CancellationToken cancellationToken = default);

    Task<IEnumerable<string>> GetKeywordsAsync();
}
