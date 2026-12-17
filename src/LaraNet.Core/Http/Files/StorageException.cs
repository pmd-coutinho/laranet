namespace LaraNet.Storage;

public class StorageException : IOException
{
    public StorageException(string message) : base(message) { }
    public StorageException(string message, Exception innerException) : base(message, innerException) { }
}
