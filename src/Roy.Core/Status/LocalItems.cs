namespace Roy.Core.Status;

/// <summary>Этап 6: файл папки для окна (поиск файла для истории, список конфликтов).</summary>
public sealed record LocalFileItem(string Folder, string Path, long Size, DateTimeOffset Modified);
