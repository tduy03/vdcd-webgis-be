using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VDCD.Business.IService;
using VDCD.Business.Service;
using VDCD.DataAccess;
using VDCD.Worker;

var builder = Host.CreateApplicationBuilder(args);

// Cấu hình DbContext
// Program.cs
builder.Services.AddDbContext<AppDbContext>(options =>
	options.UseNpgsql(
		builder.Configuration.GetConnectionString("DefaultConnection"),
		x => x.UseNetTopologySuite()  // PHẢI CÓ DÒNG NÀY
	)
);

// Cấu hình RabbitMQ settings
builder.Services.Configure<RabbitMqSettings>(
	builder.Configuration.GetSection("RabbitMq"));
builder.Services.AddScoped(typeof(IRepository<>), typeof(GenericRepository<>));
builder.Services.AddScoped<IGeoserverService, GeoserverService>();
// Đăng ký Worker
builder.Services.AddHostedService<Worker>();
var host = builder.Build();
host.Run();