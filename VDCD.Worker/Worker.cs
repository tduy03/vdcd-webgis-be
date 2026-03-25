	using Microsoft.Extensions.Options;
	using RabbitMQ.Client;
	using RabbitMQ.Client.Events;
	using VDCD.DataAccess;
	using VDCD.Entities.Entities;
	using VDCD.Worker;
	using System;
	using System.Threading;
	using System.Threading.Tasks;
	using System.Text.Json;
	using System.Text;
using VDCD.Business.IService;
public class Worker : BackgroundService
	{
		private readonly RabbitMqSettings _settings;
		private readonly IServiceProvider _serviceProvider;
		private IConnection _connection;
		private IChannel _channel;

		public Worker(IOptions<RabbitMqSettings> settings, IServiceProvider serviceProvider)
		{
			_settings = settings.Value;
			_serviceProvider = serviceProvider;
		}

		protected override async Task ExecuteAsync(CancellationToken stoppingToken)
		{
			var factory = new ConnectionFactory
			{
				HostName = _settings.Host,
				Port = _settings.Port,
				UserName = _settings.User,
				Password = _settings.Password,
				VirtualHost = _settings.VirtualHost
			};

			_connection = await factory.CreateConnectionAsync();
			_channel = await _connection.CreateChannelAsync();

			await _channel.QueueDeclareAsync(
				queue: _settings.Queue,
				durable: true,
				exclusive: false,
				autoDelete: false);

			await _channel.BasicQosAsync(0, 1, false);

			Console.WriteLine("✅ Worker started...");

			var consumer = new AsyncEventingBasicConsumer(_channel);

			consumer.ReceivedAsync += async (model, ea) =>
			{
				// Tạo scope cho mỗi message
				using (var scope = _serviceProvider.CreateScope())
				{
					try
					{
						var json = Encoding.UTF8.GetString(ea.Body.ToArray());
						var file = JsonSerializer.Deserialize<VDCD.Entities.Entities.File>(json);

						Console.WriteLine($"📥 Received: {file.FileName}");

						// Lấy các scoped services từ scope
						var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
						var fileRepository = scope.ServiceProvider.GetRequiredService<IRepository<VDCD.Entities.Entities.File>>();
						var layerRepository = scope.ServiceProvider.GetRequiredService<IRepository<Layer>>();
						var featureRepository = scope.ServiceProvider.GetRequiredService<IRepository<Feature>>();
						var geoserverService = scope.ServiceProvider.GetRequiredService<IGeoserverService>();

						// Lấy file từ database
						var dbFile = fileRepository.Get(file.Id);
						if (dbFile == null)
						{
							Console.WriteLine($"❌ File not found in database: {file.Id}");
							await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
							return;
						}

						try
						{
							// Cập nhật trạng thái
							dbFile.Status = "processing";
							fileRepository.Update(dbFile);

							// Xử lý file
							var gdalService = new GdalService(dbContext, layerRepository, featureRepository, geoserverService);
							await gdalService.ProcessAsync(dbFile);

							// Acknowledge thành công
							await _channel.BasicAckAsync(ea.DeliveryTag, false);
							Console.WriteLine($"✅ Processed successfully: {file.FileName}");
						}
						catch (Exception ex)
						{
							dbFile.Status = "failed";
							 fileRepository.Update(dbFile);
							Console.WriteLine($"❌ Processing failed: {ex.Message}");
							await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
						}
					}
					catch (Exception ex)
					{
						Console.WriteLine("❌ Fatal Error: " + ex.Message);
						await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
					}
				}
			};

			await _channel.BasicConsumeAsync(_settings.Queue, false, consumer);

			// Giữ worker sống
			while (!stoppingToken.IsCancellationRequested)
			{
				await Task.Delay(1000, stoppingToken);
			}
		}

		public override async Task StopAsync(CancellationToken cancellationToken)
		{
			Console.WriteLine("🛑 Worker stopping...");

			if (_channel != null)
			{
				if (_channel.IsOpen)
					await _channel.CloseAsync();
				await _channel.DisposeAsync();
			}

			if (_connection != null)
			{
				if (_connection.IsOpen)
					await _connection.CloseAsync();
				await _connection.DisposeAsync();
			}

			await base.StopAsync(cancellationToken);
		}
	}