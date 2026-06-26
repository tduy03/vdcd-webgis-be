using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VDCD.Areas.Admin.Models;
using VDCD.Business.IService;
using VDCD.Business.RabbitMq;

namespace VDCD.Areas.Admin.Controllers
{
	[Route("api/admin/[controller]")]
	[ApiController]
	[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
	public class FilesController : ControllerBase  // Sửa từ Controller thành ControllerBase
	{
		private readonly IFileService _fileService;
		private readonly RabbitMqService _rabbitMqService;
		private readonly IWebHostEnvironment _env;

		public FilesController(
			IFileService fileService,
			RabbitMqService rabbitMqService,
			IWebHostEnvironment env)
		{
			_fileService = fileService;
			_rabbitMqService = rabbitMqService;
			_env = env;
		}

		[HttpPost("upload")]
		[Consumes("multipart/form-data")]
		[DisableRequestSizeLimit]
		[RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue, ValueLengthLimit = int.MaxValue)]
		public async Task<IActionResult> UploadFile([FromForm] FileUploadRequest request)
		{
			try
			{
				// Kiểm tra file
				if (request?.File == null || request.File.Length == 0)
					return BadRequest("No file uploaded");

				// Kiểm tra định dạng file
				var extension = Path.GetExtension(request.File.FileName).ToLower();
				var allowedExtensions = new[] { ".tif", ".tiff", ".dwg", ".dxf" }; // Thêm .dxf

				if (!allowedExtensions.Contains(extension))
					return BadRequest("Only .tif, .dwg and .dxf files are allowed");

				// Tạo thư mục upload
				var uploadFolder = Path.Combine(_env.ContentRootPath, "Uploads");
				if (!Directory.Exists(uploadFolder))
					Directory.CreateDirectory(uploadFolder);

				// Tạo tên file duy nhất
				var fileName = $"{Guid.NewGuid()}_{request.File.FileName}";
				var filePath = Path.Combine(uploadFolder, fileName);

				// Lưu file
				using (var stream = new FileStream(filePath, FileMode.Create))
				{
					await request.File.CopyToAsync(stream);
				}

				// Xác định loại file
				string fileType;
				if (extension == ".dwg")
					fileType = "dwg";
				else if (extension == ".dxf")
					fileType = "dxf";
				else
					fileType = "geotiff";

				// Tạo entity File
				var fileEntity = new VDCD.Entities.Entities.File
				{
					ProjectId = request.ProjectId,
					FileName = request.File.FileName,
					FilePath = filePath,
					FileType = fileType,
					Status = "uploaded",
				};

				// Lưu vào database
				var savedFile = await _fileService.CreateFileAsync(fileEntity);

				// Gửi message vào RabbitMQ
				await _rabbitMqService.PublishFileAsync(savedFile);

				return Ok(new
				{
					savedFile.Id,
					savedFile.FileName,
					savedFile.Status,
					Message = "File uploaded successfully and queued for processing"
				});
			}
			catch (Exception ex)
			{
				return StatusCode(500, $"Internal server error: {ex.Message}");
			}
		}
	}
}