using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VDCD.Business.Service;
using VDCD.Entities.Entities;

namespace VDCD.Business.IService
{
	public interface IProjectService
	{
		Task<Project?> GetAsync(int id);
		Task<List<Project>> GetAllAsync();
		Task<bool> CreateAsync(Project project);
		Task<ProjectLayerResponseDto> GetInfoLayers(int projectId);
	}
}
