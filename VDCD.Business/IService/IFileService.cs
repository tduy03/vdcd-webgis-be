using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VDCD.Business.IService
{
	public interface IFileService
	{
		Task<VDCD.Entities.Entities.File> CreateFileAsync(VDCD.Entities.Entities.File file);
		Task<VDCD.Entities.Entities.File> GetFileByIdAsync(long id);
		Task<IEnumerable<VDCD.Entities.Entities.File>> GetFilesByProjectIdAsync(long projectId);
		Task<IEnumerable<VDCD.Entities.Entities.File>> GetAll();
		Task UpdateFileStatusAsync(long id, string status);

	}
}
