using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.AspNetCore.DataProtection.Repositories;
using System.Xml.Linq;

namespace AzureDevOpsBackup.Services.Authentication;

public sealed class AzureKeyRing(BlobClient blob) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements() => Read().Document.Elements().ToArray();

    public void StoreElement(XElement element, string friendlyName)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var (document, tag) = Read();
            document.Add(new XElement(element));
            try
            {
                blob.Upload(BinaryData.FromString(document.ToString(SaveOptions.DisableFormatting)), new BlobUploadOptions
                {
                    Conditions = tag is { } existing ? new BlobRequestConditions { IfMatch = existing }
                        : new BlobRequestConditions { IfNoneMatch = ETag.All }
                });
                return;
            }
            catch (RequestFailedException e) when (e.Status is 409 or 412) { }
        }
        throw new IOException("KeyRingWriteConflict");
    }

    private (XElement Document, ETag? Tag) Read()
    {
        try
        {
            var value = blob.DownloadContent().Value;
            return (XElement.Parse(value.Content.ToString()), value.Details.ETag);
        }
        catch (RequestFailedException e) when (e.Status == 404 && e.ErrorCode == "BlobNotFound")
        {
            return (new XElement("keyring"), null);
        }
    }
}

