namespace VDCD.Areas.Admin.Models
{
	public class FileUploadRequest
	{
		public IFormFile File { get; set; }
		public long? ProjectId { get; set; }
	}
}
