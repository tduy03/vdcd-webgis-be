using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using PdfiumViewer;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tesseract;
namespace BaseBackend.Controllers
{
	[ApiController]
	[Route("api/[controller]")]
	public class PdfOcrController : ControllerBase
	{
		private readonly IConfiguration _config;

		public PdfOcrController(IConfiguration config)
		{
			_config = config;
		}

		[HttpPost("pdf")]
		[RequestSizeLimit(50_000_000)]
		public async Task<IActionResult> OcrPdf(IFormFile file, [FromQuery] string lang = "eng", [FromQuery] int dpi = 300)
		{
			if (file == null || file.Length == 0)
				return BadRequest("No file uploaded");

			var tessDataPath = _config["Ocr:TessDataPath"];
			if (string.IsNullOrEmpty(tessDataPath) || !Directory.Exists(tessDataPath))
				return StatusCode(500, "Tessdata path not found");

			try
			{
				// Load the uploaded PDF into memory to avoid locking a temp file on disk
				await using var uploadMs = new MemoryStream();
				await file.CopyToAsync(uploadMs);
				var pdfBytes = uploadMs.ToArray();

				// Use a memory stream created from the bytes so PdfDocument doesn't lock a temp file
				using var pdfStream = new MemoryStream(pdfBytes);
				var results = new List<object>();

				using var document = PdfDocument.Load(pdfStream);
				using var engine = new TesseractEngine(tessDataPath, lang, EngineMode.Default);

				for (int i = 0; i < document.PageCount; i++)
				{
					using var image = document.Render(i, dpi, dpi, true);

					await using var ms = new MemoryStream();
					image.Save(ms, System.Drawing.Imaging.ImageFormat.Png);

					using var pix = Pix.LoadFromMemory(ms.ToArray());
					using var page = engine.Process(pix);

					results.Add(new
					{
						Page = i + 1,
						Text = page.GetText()?.Trim(),
						Confidence = page.GetMeanConfidence()
					});
				}

				return Ok(new { pages = results });
			}
			catch (Exception ex)
			{
				return StatusCode(500, ex.Message);
			}
		}
		[HttpPost("pdf1")]
		[RequestSizeLimit(50_000_000)]
		public async Task<IActionResult> OcrPdf1(IFormFile file, [FromQuery] string lang = "eng", [FromQuery] int dpi = 300)
		{
			if (file == null || file.Length == 0)
				return BadRequest("No file uploaded");

			var tessDataPath = _config["Ocr:TessDataPath"];
			if (string.IsNullOrEmpty(tessDataPath) || !Directory.Exists(tessDataPath))
				return StatusCode(500, "Tessdata path not found");

			try
			{
				await using var uploadMs = new MemoryStream();
				await file.CopyToAsync(uploadMs);
				var pdfBytes = uploadMs.ToArray();

				using var pdfStream = new MemoryStream(pdfBytes);
				var results = new List<object>();
				var fullText = new StringBuilder();

				using var document = PdfDocument.Load(pdfStream);
				using var engine = new TesseractEngine(tessDataPath, lang, EngineMode.Default);

				for (int i = 0; i < document.PageCount; i++)
				{
					using var image = document.Render(i, dpi, dpi, true);

					await using var ms = new MemoryStream();
					image.Save(ms, System.Drawing.Imaging.ImageFormat.Png);

					using var pix = Pix.LoadFromMemory(ms.ToArray());
					using var page = engine.Process(pix);

					var text = page.GetText()?.Trim();

					fullText.AppendLine(text);

					results.Add(new
					{
						Page = i + 1,
						Text = text,
						Confidence = page.GetMeanConfidence()
					});
				}

				// extract data using template
				var templatePath = Path.Combine("templates", "domain.json");
				var extracted = ExtractFields(fullText.ToString(), templatePath);

				return Ok(new
				{
					pages = results,
					data = extracted
				});
			}
			catch (Exception ex)
			{
				return StatusCode(500, ex.Message);
			}
		}
		private static Dictionary<string, string> ExtractFields(string text, string templatePath)
		{
			var json = System.IO.File.ReadAllText(templatePath);
			var template = JsonSerializer.Deserialize<Dictionary<string, object>>(json);

			var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(
				template["fields"].ToString()
			);

			var result = new Dictionary<string, string>();

			foreach (var field in fields)
			{
				var match = Regex.Match(text, field.Value, RegexOptions.IgnoreCase);
				if (match.Success)
					result[field.Key] = match.Groups.Count > 1 ? match.Groups[1].Value.Trim() : match.Value;
			}

			return result;
		}
	}

}