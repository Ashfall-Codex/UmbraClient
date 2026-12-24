namespace UmbraSync.Modules.Housing.Services;

public sealed class FilesUnreachedException(Exception cause) : Exception("Le serveur de fichiers n'a pas répondu", cause);
