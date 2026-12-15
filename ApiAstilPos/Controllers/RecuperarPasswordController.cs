using ApiAstilPos.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;

namespace ApiAstilPos.Controllers
{
    [ApiController]
    [Route("api")]
    public class RecuperarPasswordController : ControllerBase
    {
        private readonly IConfiguration _configuration;
        private readonly ILogger<RecuperarPasswordController> _logger;

        public RecuperarPasswordController(
            IConfiguration configuration,
            ILogger<RecuperarPasswordController> logger)
        {
            _configuration = configuration;
            _logger = logger;
        }

        private string GetConnectionString()
        {
            return _configuration.GetConnectionString("SqlConnectionString") ?? string.Empty;
        }

        [HttpPost("recuperar-password")]
        public async Task<IActionResult> SolicitarRecuperacion([FromBody] RecuperarPasswordRequest request)
        {
            _logger.LogInformation("Solicitando recuperación de contraseña");

            if (request == null || string.IsNullOrWhiteSpace(request.Identificador))
            {
                return BadRequest(new { error = true, mensaje = "Debe ingresar su usuario o correo electrónico." });
            }

            try
            {
                string identificador = request.Identificador.Trim();

                // Generar token seguro URL-safe
                byte[] tokenBytes = RandomNumberGenerator.GetBytes(32);
                string token = Convert.ToBase64String(tokenBytes)
                    .Replace("+", "-")
                    .Replace("/", "_")
                    .TrimEnd('=');

                DateTime fechaExpiracion = DateTime.UtcNow.AddMinutes(30);

                bool encontrado = false;
                string email = string.Empty;
                string nombreUsuario = string.Empty;

                using (var connection = new SqlConnection(GetConnectionString()))
                {
                    await connection.OpenAsync();

                    using (var command = new SqlCommand("sp_CrearTokenRecuperacion", connection))
                    {
                        command.CommandType = CommandType.StoredProcedure;
                        command.Parameters.Add("@Identificador", SqlDbType.NVarChar, 255).Value = identificador;
                        command.Parameters.Add("@Token", SqlDbType.NVarChar, 255).Value = token;

                        using (var reader = await command.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                encontrado = reader["Encontrado"] != DBNull.Value && Convert.ToBoolean(reader["Encontrado"]);
                                email = reader["Email"] == DBNull.Value ? string.Empty : reader["Email"].ToString() ?? string.Empty;
                                nombreUsuario = reader["NombreUsuario"] == DBNull.Value ? string.Empty : reader["NombreUsuario"].ToString() ?? string.Empty;
                            }
                        }
                    }
                }

                // Por seguridad, respondemos mensaje genérico tanto si existe como si no
                if (encontrado && !string.IsNullOrWhiteSpace(email))
                {
                    string frontendUrl = _configuration["FrontendUrl"] ?? "https://storagepositq.z13.web.core.windows.net/";
                    string enlace = $"{frontendUrl.TrimEnd('/')}/restablecer-password?token={Uri.EscapeDataString(token)}";

                    await EnviarCorreoRecuperacion(email, nombreUsuario, enlace);
                    _logger.LogInformation($"Correo de recuperación enviado para el usuario: {nombreUsuario}");
                }

                return Ok(new
                {
                    error = false,
                    mensaje = "Si el usuario o correo existe y tiene un correo registrado, se enviaron las instrucciones de recuperación."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error al solicitar recuperación de contraseña: {ex.Message}");
                return StatusCode(500, new { error = true, mensaje = $"Error interno: {ex.Message}" });
            }
        }

        [HttpPost("restablecer-password")]
        public async Task<IActionResult> RestablecerPassword([FromBody] RestablecerPasswordRequest request)
        {
            _logger.LogInformation("Restableciendo contraseña con token");

            if (request == null || string.IsNullOrWhiteSpace(request.Token) || string.IsNullOrWhiteSpace(request.NuevaPassword))
            {
                return BadRequest(new { error = true, mensaje = "El token y la nueva contraseña son obligatorios." });
            }

            if (request.NuevaPassword.Length < 6)
            {
                return BadRequest(new { error = true, mensaje = "La contraseña debe tener al menos 6 caracteres." });
            }

            try
            {
                bool exito = false;
                string mensaje = "No fue posible restablecer la contraseña.";

                using (var connection = new SqlConnection(GetConnectionString()))
                {
                    await connection.OpenAsync();

                    using (var command = new SqlCommand("sp_RestablecerPassword", connection))
                    {
                        command.CommandType = CommandType.StoredProcedure;
                        command.Parameters.Add("@Token", SqlDbType.NVarChar, 255).Value = request.Token.Trim();
                        command.Parameters.Add("@NuevaPasswordHash", SqlDbType.NVarChar, 500).Value = request.NuevaPassword;

                        using (var reader = await command.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                exito = reader["Exito"] != DBNull.Value && Convert.ToBoolean(reader["Exito"]);
                                mensaje = reader["Mensaje"]?.ToString() ?? mensaje;
                            }
                        }
                    }
                }

                if (!exito)
                {
                    return BadRequest(new { error = true, mensaje });
                }

                return Ok(new { error = false, mensaje });
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error al restablecer contraseña: {ex.Message}");
                return StatusCode(500, new { error = true, mensaje = $"Error interno: {ex.Message}" });
            }
        }

        private async Task EnviarCorreoRecuperacion(string destinoEmail, string nombreUsuario, string enlace)
        {
            string host = _configuration["Email:SmtpServer"] ?? string.Empty;
            int port = int.TryParse(_configuration["Email:SmtpPort"], out int p) ? p : 587;
            bool enableSsl = bool.TryParse(_configuration["Email:EnableSsl"], out bool ssl) ? ssl : true;
            string user = _configuration["Email:Username"] ?? string.Empty;
            string password = _configuration["Email:Password"] ?? string.Empty;
            string fromEmail = _configuration["Email:FromEmail"] ?? user;
            string fromName = _configuration["Email:FromName"] ?? "Astil - Soporte";

            if (string.IsNullOrWhiteSpace(host))
            {
                throw new InvalidOperationException("Falta configurar Email:SmtpServer en appsettings.json.");
            }

            if (string.IsNullOrWhiteSpace(fromEmail))
            {
                throw new InvalidOperationException("Falta configurar Email:Username o Email:FromEmail en appsettings.json.");
            }

            if (string.IsNullOrWhiteSpace(destinoEmail))
            {
                throw new InvalidOperationException("El correo del usuario destino está vacío.");
            }

            using (var client = new SmtpClient(host, port))
            {
                client.EnableSsl = enableSsl;
                client.Credentials = new NetworkCredential(user, password);

                using (var mail = new MailMessage())
                {
                    mail.From = new MailAddress(fromEmail, fromName);
                    mail.To.Add(destinoEmail);
                    mail.Subject = "Recuperación de contraseña";
                    mail.IsBodyHtml = true;
                    mail.Body = $@"
                <p>Hola <strong>{WebUtility.HtmlEncode(nombreUsuario)}</strong>,</p>
                <p>Recibimos una solicitud para restablecer tu contraseña.</p>
                <p>Haz clic en el siguiente enlace para crear una nueva contraseña (es válido por 30 minutos):</p>
                <p><a href=""{enlace}"">{enlace}</a></p>
                <p>Si tú no solicitaste este cambio, ignora este mensaje.</p>";

                    await client.SendMailAsync(mail);
                }
            }
        }
    }
}