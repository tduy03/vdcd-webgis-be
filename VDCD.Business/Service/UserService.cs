
using Microsoft.Extensions.Caching.Distributed;
using System.Text.Json;
using VDCD.Business.IService;
using VDCD.DataAccess;
using VDCD.Entities.Entities;
using VDCD.Entities.DTO.Request;

namespace VDCD.Business.Service
{
	public class UserService : IUserService
	{
		private readonly IRepository<User> _repo;
		private readonly AppDbContext _context;
		private readonly IDistributedCache _cache;
		private readonly IActivityLogService _activityLogService;
		private const int CacheSeconds = 3600;

		public UserService(IRepository<User> repo,
						   AppDbContext context,
						   IDistributedCache cache,
						   IActivityLogService activityLogService)
		{
			_repo = repo;
			_context = context;
			_cache = cache;
			_activityLogService = activityLogService;
		}

		public async Task<User?> GetAsync(int id)
		{
			var cacheKey = $"user:{id}";
			var cached = await _cache.GetStringAsync(cacheKey);
			User? user;

			if (!string.IsNullOrEmpty(cached))
			{
				user = JsonSerializer.Deserialize<User>(cached);
			}
			else
			{
				user = _repo.Get(true, x => x.Id == id);
				if (user == null)
					return null;

				var json = JsonSerializer.Serialize(user);
				var options = new DistributedCacheEntryOptions
				{
					AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(CacheSeconds)
				};
				await _cache.SetStringAsync(cacheKey, json, options);
			}

			// remove sensitive data before returning
			if (user != null)
				user.PasswordHash = string.Empty;

			await _activityLogService.LogAsync(null, "GetUser", "User", id.ToString(), $"Fetched user {user?.Username}");

			return user;
		}

		public async Task<int> SaveAsync(UserSaveRequest request)
		{
			if (request == null)
				throw new ArgumentNullException(nameof(request));

			User user;
			var now = DateTime.UtcNow;

			if (request.Id > 0)
			{
				user = _repo.Get(false, x => x.Id == request.Id) ?? throw new KeyNotFoundException("User not found");

				user.Email = request.Email;
				user.FullName = request.FullName;
				user.Phone = request.Phone;
				user.Status = request.Status;
				user.UpdatedAt = now;

				if (!string.IsNullOrEmpty(request.Password))
				{
					user.PasswordHash = ComputeSha256Hash(request.Password);
				}

				_repo.Update(user);
				await _context.SaveChangesAsync();

				await _cache.RemoveAsync($"user:{user.Id}");
				await _activityLogService.LogAsync(null, "UpdateUser", "User", user.Id.ToString(), $"Updated user {user.Username}");

				return user.Id;
			}
			else
			{
				user = new User
				{
					Username = request.Username!,
					Email = request.Email,
					FullName = request.FullName,
					Phone = request.Phone,
					Status = request.Status,
					CreatedAt = now,
					PasswordHash = string.IsNullOrEmpty(request.Password) ? string.Empty : ComputeSha256Hash(request.Password)
				};

				_repo.Create(user);
				await _context.SaveChangesAsync();

				await _activityLogService.LogAsync(null, "CreateUser", "User", user.Id.ToString(), $"Created user {user.Username}");

				return user.Id;
			}
		}

		public async Task DeleteAsync(int id)
		{
			var user = _repo.Get(false, x => x.Id == id) ?? throw new KeyNotFoundException("User not found");

			_repo.Delete(user);
			await _context.SaveChangesAsync();

			await _cache.RemoveAsync($"user:{id}");
			await _activityLogService.LogAsync(null, "DeleteUser", "User", id.ToString(), $"Deleted user {user.Username}");
		}

		private static string ComputeSha256Hash(string rawData)
		{
			using var sha256 = System.Security.Cryptography.SHA256.Create();
			var bytes = System.Text.Encoding.UTF8.GetBytes(rawData);
			var hashBytes = sha256.ComputeHash(bytes);
			var sb = new System.Text.StringBuilder();
			foreach (var b in hashBytes)
				sb.Append(b.ToString("x2"));

			return sb.ToString();
		}
	}
}