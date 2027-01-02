using System.Text;
using Anthropic.Models.Beta.Messages;

namespace CoinOp.Intake.Worker.Receipts;

/// <summary>A file as the Claude API takes it: an image, a PDF or plain text. Shared by the receipt (#19) and document (#48) readers.</summary>
public static class ClaudeAttachments
{
    /// <summary>The content block for the file, or null when the API cannot take it (another type, or too big).</summary>
    public static BetaContentBlockParam? For(string contentType, byte[] content, int maxImageBytes, int maxTextChars)
    {
        switch (contentType)
        {
            case "image/jpeg" or "image/png" when content.Length <= maxImageBytes:
                return new BetaImageBlockParam
                {
                    Source = new BetaBase64ImageSource
                    {
                        Data = Convert.ToBase64String(content),
                        MediaType = contentType == "image/png" ? MediaType.ImagePng : MediaType.ImageJpeg,
                    },
                };
            case "application/pdf":
                return new BetaRequestDocumentBlock { Source = new BetaBase64PdfSource { Data = Convert.ToBase64String(content) } };
            case "text/html" or "text/plain":
                var text = Encoding.UTF8.GetString(content);
                if (text.Length > maxTextChars) return null;
                return new BetaRequestDocumentBlock { Source = new BetaPlainTextSource { Data = text } };
            default:
                return null;
        }
    }
}
