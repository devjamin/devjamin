/*
    MediaUploadController.cs, handles uploading media files to Cloudflare Images when creating or editing articles.
    Files are checked to really be JPEG or PNG and at most 10 MB, then uploaded as they are:
    Cloudflare Images makes the resized copies the pages ask for (w=800 and so on).

    Supported file types: JPEG, PNG

    - POST: /API/Upload-Media
        IFormFile:
        {
            "File": File,
            "ArticleId": int (optional, don't have yet when creating a new article)
        }
    - POST: /API/Select-Cover-Image
        {
            "MediaId": int,
            "ArticleId": int (optional, don't have yet when creating a new article)
        }
    - DELETE: /API/Delete-Media/{mediaId}
*/
using devjamin.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace devjamin.Controllers
{
    [Route("API")]
    [Authorize]
    [ApiController]
    public class MediaUploadController(IConfiguration configuration, BlogDbContext context, IHttpClientFactory httpClientFactory) : Controller
    {
        private readonly IConfiguration _configuration = configuration;
        private readonly BlogDbContext _context = context;
        private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
        readonly List<string> allowedFileContentTypes =
            [
                "image/jpeg",
                "image/png"
            ];

        // POST: API/Upload-Media
        [HttpPost("Upload-Media")]
        [RequestSizeLimit(26_214_400)] // 25MB limit
        [RequestFormLimits(MultipartBodyLengthLimit = 26_214_400)] // 25MB limit for multipart forms
        public async Task<IActionResult> UploadMedia(IFormFile file)
        {
            // Ensure file is uploaded
            if (file == null || file.Length == 0)
            {
                return BadRequest(new { Error = "Upload a file." });
            }

            // Get ArticleId from the form data and ensure it's a valid integer
            if (!Request.Form.TryGetValue("ArticleId", out var articleIdValues) || !int.TryParse(articleIdValues, out int articleId))
            {
                return BadRequest(new { Error = "A valid ArticleId is required." });
            }

            // Cloudflare Images refuses files over 10 MB
            if (file.Length > MaxUploadBytes)
            {
                return StatusCode(413, new { Error = $"Image is {file.Length / 1_048_576.0:0.0} MB; the limit is 10 MB. Export it smaller and try again." });
            }

            // Trust the file's first bytes, not the type the browser claims
            var contentType = await DetectImageTypeAsync(file);
            if (contentType == null || !allowedFileContentTypes.Contains(contentType))
            {
                return StatusCode(415, new { Error = $"Invalid file type. Accepts only: {string.Join(", ", allowedFileContentTypes)}" });
            }

            Stream fileStream = file.OpenReadStream();
            try
            {
                // Upload file to Cloudflare Images
                var uploadResult = await UploadFileAsync(file.FileName, fileStream, contentType, articleId);

                return Ok(uploadResult);
            }
            catch (Exception exp)
            {
                return BadRequest(new { Error = exp.Message });
            }
            finally
            {
                fileStream.Close();
            }
        }

        // Uploads file to Cloudflare Images
        private class UploadResult
        {
            public int MediaId { get; set; }
            public string FilePath { get; set; } = "";
        }

        private async Task<UploadResult> UploadFileAsync(string fileName, Stream fileStream, string contentType, int articleId)
        {
            var accountId = _configuration.GetValue<string>("CloudflareImages:AccountId");
            var apiKey = _configuration.GetValue<string>("CloudflareImages:ApiKey");

            if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(apiKey))
            {
                throw new Exception("Cloudflare configuration is missing.");
            }

            var client = _httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            // Create custom filename with article ID while preserving extension
            var fileExtension = Path.GetExtension(fileName);
            var customFileName = $"Upload from Devjamin Article: {articleId}{fileExtension}";

            var formData = new MultipartFormDataContent();
            formData.Add(new StreamContent(fileStream), "file", customFileName);

            var response = await client.PostAsync($"https://api.cloudflare.com/client/v4/accounts/{accountId}/images/v1", formData);

            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync();
                throw new Exception($"Failed to upload file to Cloudflare Images: {response.StatusCode}. Response: {errorContent}");
            }

            var responseContent = await response.Content.ReadAsStringAsync();
            var cloudflareResponse = JsonSerializer.Deserialize<CloudflareResponse>(responseContent);

            if (cloudflareResponse?.Success != true)
            {
                throw new Exception($"Failed to upload to Cloudflare Images. Response: {responseContent}");
            }

            if (string.IsNullOrEmpty(cloudflareResponse.Result?.Id))
            {
                throw new Exception($"No image ID returned from Cloudflare. Response: {responseContent}");
            }

            // Add image to database
            var media = new BlogMedia
            {
                ContentType = contentType,
                BlogPostId = articleId,
                FilePath = cloudflareResponse.Result.Id,
                CreatedDate = DateTime.UtcNow
            };
            _context.BlogMedia.Add(media);
            await _context.SaveChangesAsync();

            var result = new UploadResult
            {
                MediaId = media.MediaId,
                FilePath = media.FilePath
            };

            return result;
        }

        private class CloudflareResponse
        {
            [JsonPropertyName("success")]
            public bool Success { get; set; }

            [JsonPropertyName("result")]
            public CloudflareResult? Result { get; set; }

            [JsonPropertyName("errors")]
            public List<CloudflareError>? Errors { get; set; }

            [JsonPropertyName("messages")]
            public List<string>? Messages { get; set; }
        }

        private class CloudflareResult
        {
            [JsonPropertyName("id")]
            public string? Id { get; set; }

            [JsonPropertyName("filename")]
            public string? Filename { get; set; }

            [JsonPropertyName("uploaded")]
            public DateTime? Uploaded { get; set; }

            [JsonPropertyName("requireSignedURLs")]
            public bool RequireSignedURLs { get; set; }

            [JsonPropertyName("variants")]
            public List<string>? Variants { get; set; }
        }

        private class CloudflareError
        {
            [JsonPropertyName("code")]
            public int Code { get; set; }

            [JsonPropertyName("message")]
            public string? Message { get; set; }
        }

        // Model to capture incoming data
        public class CoverImageSelectionModel
        {
            public int ArticleId { get; set; }
            public int MediaId { get; set; }
        }

        // POST: API/Select-Cover-Image
        [HttpPost("Select-Cover-Image")]
        public async Task<IActionResult> SelectCoverImage([FromBody] CoverImageSelectionModel model)
        {
            if (model == null)
            {
                return BadRequest(new { Error = "Invalid request payload." });
            }

            // Validate article exists
            var article = await _context.BlogPosts.FindAsync(model.ArticleId);
            if (article == null)
            {
                return NotFound(new { Error = "Article not found." });
            }

            // Validate media belongs to article
            var media = await _context.BlogMedia.FirstOrDefaultAsync(m => m.MediaId == model.MediaId && m.BlogPostId == model.ArticleId);
            if (media == null)
            {
                return NotFound(new { Error = "Media not found or does not belong to the specified article." });
            }

            // Toggle the IsCoverImage status
            if (media.IsCoverImage)
            {
                // If already the cover image, remove the flag
                media.IsCoverImage = false;
            }
            else
            {
                // If not the cover image, first clear any existing cover image flag
                var allMedia = await _context.BlogMedia.Where(m => m.BlogPostId == model.ArticleId).ToListAsync();
                foreach (var m in allMedia)
                {
                    m.IsCoverImage = false;
                }

                // Then mark selected media as the cover image
                media.IsCoverImage = true;
            }

            await _context.SaveChangesAsync();

            return Ok(new { Message = "Cover image status updated successfully." });
        }

        // DELETE: API/Delete-Media/{mediaId}
        [HttpDelete("Delete-Media/{mediaId}")]
        public async Task<IActionResult> DeleteMedia(int mediaId)
        {
            // Fetch the media item to be deleted
            var mediaItem = await _context.BlogMedia.FindAsync(mediaId);
            if (mediaItem == null)
            {
                return NotFound(new { Error = "Media not found." });
            }

            // Disallow if media item is marked as a cover image
            if (mediaItem.IsCoverImage)
            {
                return BadRequest(new { Error = "Cannot delete a cover image." });
            }

            var accountId = _configuration.GetValue<string>("CloudflareImages:AccountId");
            var apiKey = _configuration.GetValue<string>("CloudflareImages:ApiKey");

            if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(apiKey))
            {
                throw new Exception("Cloudflare configuration is missing.");
            }

            var client = _httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            var response = await client.DeleteAsync($"https://api.cloudflare.com/client/v4/accounts/{accountId}/images/v1/{mediaItem.FilePath}");

            if (!response.IsSuccessStatusCode)
            {
                return StatusCode(500, new { Error = $"Error deleting media from Cloudflare Images: {response.StatusCode}" });
            }

            // Proceed with deletion from database if successful Cloudflare deletion
            _context.BlogMedia.Remove(mediaItem);
            await _context.SaveChangesAsync();

            return Ok(new { Message = "Media deleted successfully." });
        }

        private const long MaxUploadBytes = 10 * 1024 * 1024;

        private static readonly byte[] JpegSignature = [0xFF, 0xD8, 0xFF];
        private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

        // Returns "image/jpeg" or "image/png" from the file's first bytes, or null
        private static async Task<string?> DetectImageTypeAsync(IFormFile file)
        {
            var header = new byte[8];
            await using var stream = file.OpenReadStream();
            var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false);
            var bytes = header.AsSpan(0, read);
            if (bytes.StartsWith(JpegSignature))
            {
                return "image/jpeg";
            }
            if (bytes.StartsWith(PngSignature))
            {
                return "image/png";
            }
            return null;
        }
    }
}
