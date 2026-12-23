namespace DemoAgent.Shared.Storage;

/// <summary>OBJECT_STORE_PROVIDER: <c>file</c> (local disk, local/dev/test only) or <c>s3</c> (S3, MinIO or another S3-compatible store).</summary>
public enum ObjectStoreProvider
{
    File,
    S3,
}
