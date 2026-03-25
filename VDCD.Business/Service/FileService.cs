using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VDCD.Business.IService;
using VDCD.DataAccess;
using VDCD.Entities.Entities;

namespace VDCD.Business.Service
{
	public class FileService : IFileService
	{
		private readonly AppDbContext _context;
		private readonly IRepository<Entities.Entities.File> _fileRepository;
		private readonly ICacheService _cacheService;
		public FileService(AppDbContext context,IRepository<Entities.Entities.File> repository,ICacheService cacheService) {
			_context = context;
			_fileRepository = repository;
			_cacheService = cacheService;
		}
		public async Task<Entities.Entities.File> CreateFileAsync(Entities.Entities.File file)
		{
			_fileRepository.Create(file);
			_context.SaveChanges();
			await _cacheService.RemoveAsync("file:all");
			return await Task.FromResult(file);
		}

		public async Task<IEnumerable<Entities.Entities.File>> GetAll()
		{
			var cacheKey = $"file:all";
			var cached = await _cacheService.GetAsync<List<Entities.Entities.File>>(cacheKey);
			if (cached != null)
				return cached;
			var files = _fileRepository.Gets(true);
			await _cacheService.SetAsync(cacheKey, files.ToList());

			return files;
		}

		public async Task<Entities.Entities.File> GetFileByIdAsync(long id)
		{
			var cacheKey = $"file:all";
			var cached = await _cacheService.GetAsync<List<Entities.Entities.File>>(cacheKey);
			if (cached != null)
				return cached.FirstOrDefault(x=>x.Id == id);
			var file = _fileRepository.Get(true, x => x.Id == id);
			return file;
		}	

		public async Task<IEnumerable<Entities.Entities.File>> GetFilesByProjectIdAsync(long projectId)
		{
			var cacheKey = $"file:all";
			var cached = await _cacheService.GetAsync<List<Entities.Entities.File>>(cacheKey);
			if (cached != null)
				return cached.Where(x=>x.ProjectId == projectId);
			var file = _fileRepository.Gets(true, x => x.ProjectId == projectId);
			return file;
		}

		public async Task UpdateFileStatusAsync(long id, string status)
		{	
			var file = _fileRepository.Get(false, x => x.Id == id);
			if (file == null)
				throw new Exception("File not found");
			file.Status = status;
			_fileRepository.Update(file);
			_context.SaveChanges();
			await _cacheService.RemoveAsync("file:all");
		}
	}
}
