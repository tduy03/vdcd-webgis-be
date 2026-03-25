using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using System.Text;
using System.Text.Json;
using VDCD.Business.IService;
using VDCD.Entities;
using VDCD.Entities.Models;

namespace VDCD.Business.RabbitMq
{
	public class RabbitMqService :  IAsyncDisposable
	{
		private readonly IConnection _connection;
		private readonly IChannel _channel;
		private readonly string _queueName;

		private RabbitMqService(IConnection connection, IChannel channel, string queueName)
		{
			_connection = connection;
			_channel = channel;
			_queueName = queueName;
		}

		public static async Task<RabbitMqService> CreateAsync(IOptions<RabbitMqOptions> options)
		{
			var config = options.Value;

			var factory = new ConnectionFactory()
			{
				HostName = config.Host,
				Port = config.Port,
				UserName = config.User,
				Password = config.Password,
				VirtualHost = config.VirtualHost
				// Bỏ dòng DispatchConsumersAsync
			};

			var connection = await factory.CreateConnectionAsync();
			var channel = await connection.CreateChannelAsync();

			await channel.QueueDeclareAsync(
				queue: config.Queue, // Sử dụng config.Queue
				durable: true,
				exclusive: false,
				autoDelete: false
			);

			return new RabbitMqService(connection, channel, config.Queue);
		}

		public async Task PublishAsync(object msg)
		{
			var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msg));

			var props = new BasicProperties
			{
				Persistent = true
			};

			await _channel.BasicPublishAsync(
				exchange: "",
				routingKey: _queueName, // Sử dụng _queueName thay vì hardcode
				mandatory: false,
				basicProperties: props,
				body: body
			);
		}

		public async Task PublishFileAsync(VDCD.Entities.Entities.File file)
		{
			await PublishAsync(file);
		}

		public async ValueTask DisposeAsync()
		{
			if (_channel != null && _channel.IsOpen)
			{
				await _channel.CloseAsync();
				_channel.Dispose();
			}

			if (_connection != null && _connection.IsOpen)
			{
				await _connection.CloseAsync();
				_connection.Dispose();
			}
		}
	}
}