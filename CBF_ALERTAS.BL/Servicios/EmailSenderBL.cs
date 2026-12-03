using BE;
using DA.Configuracion;
using DA.Repositorio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Text;
using System.Threading.Tasks;

namespace BL.Servicios
{
    public class EmailSenderBL : IEmailSenderBL
    {
        private readonly IAlertaNotificacionDA _notificacionDa;
        private readonly ConfiguracionConexion _config;
        private readonly ILogger<EmailSenderBL> _logger;

        public EmailSenderBL(
            IAlertaNotificacionDA notificacionDa,
            IOptions<ConfiguracionConexion> config,
            ILogger<EmailSenderBL> logger)
        {
            _notificacionDa = notificacionDa;
            _config = config.Value;
            _logger = logger;
        }

        /// <summary>
        /// Procesa la cola de correos agrupando por IdEvento para enviar un único correo con todos los destinatarios en Para (To).
        /// </summary>
        public async Task ProcesarColaCorreosAsync()
        {
            try
            {
                const int maxLote = 200;
                var pendientes = await _notificacionDa.ObtenerCorreosPendientes(top: maxLote);
                if (pendientes == null || pendientes.Count == 0)
                    return;

                var gruposPorEvento = pendientes
                    .GroupBy(c => c.IdEvento)
                    .ToList();

                // Si el lote alcanzó el límite máximo y hay múltiples eventos, posponer el último grupo
                // por si sus suscriptores quedaron divididos en el corte del TOP.
                if (pendientes.Count == maxLote && gruposPorEvento.Count > 1)
                {
                    gruposPorEvento.RemoveAt(gruposPorEvento.Count - 1);
                }

                foreach (var grupo in gruposPorEvento)
                {
                    var registros = grupo.ToList();
                    var plantilla = registros[0];
                    var destinatarios = NormalizarDestinatarios(registros.Select(r => r.DestinatarioCorreo));

                    if (destinatarios.Count == 0)
                    {
                        await ActualizarEstadoGrupoAsync(registros, false, "Sin destinatario de correo válido");
                        continue;
                    }

                    bool enviado = await EnviarCorreoAsync(destinatarios, plantilla.Asunto, plantilla.CuerpoHtml);
                    await ActualizarEstadoGrupoAsync(registros, enviado, enviado ? null : "Fallo en el envío SMTP");

                    string listaDestinatarios = string.Join(", ", destinatarios);
                    if (enviado)
                    {
                        _logger.LogInformation("Correo consolidado enviado exitosamente para Evento {IdEvento} a [{Destinatarios}] ({Registros} registros en cola)",
                            grupo.Key, listaDestinatarios, registros.Count);
                    }
                    else
                    {
                        _logger.LogWarning("Error al enviar correo consolidado para Evento {IdEvento} a [{Destinatarios}]",
                            grupo.Key, listaDestinatarios);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error durante el procesamiento de la cola de correos.");
            }
        }

        public Task<bool> EnviarCorreoAsync(string destinatario, string asunto, string cuerpoHtml)
        {
            return EnviarCorreoAsync(
                string.IsNullOrWhiteSpace(destinatario) ? Array.Empty<string>() : new[] { destinatario },
                asunto,
                cuerpoHtml);
        }

        /// <summary>
        /// Envía un único correo HTML agregando todos los destinatarios válidos en Para (To).
        /// </summary>
        public async Task<bool> EnviarCorreoAsync(IEnumerable<string> destinatarios, string asunto, string cuerpoHtml)
        {
            string resumenDestinatarios = string.Empty;
            try
            {
                if (destinatarios == null)
                    return false;

                using var message = new MailMessage
                {
                    From = new MailAddress(_config.RemitenteCorreo, _config.RemitenteNombre),
                    Subject = asunto,
                    Body = cuerpoHtml,
                    IsBodyHtml = true,
                    SubjectEncoding = Encoding.UTF8,
                    BodyEncoding = Encoding.UTF8
                };

                foreach (var correo in NormalizarDestinatarios(destinatarios))
                {
                    try
                    {
                        message.To.Add(new MailAddress(correo));
                    }
                    catch (FormatException)
                    {
                        _logger.LogWarning("Dirección de correo inválida omitida en envío consolidado: {Correo}", correo);
                    }
                }

                if (message.To.Count == 0)
                    return false;

                resumenDestinatarios = string.Join(", ", message.To.Select(a => a.Address));

                using var smtp = new SmtpClient(_config.SmtpHost, _config.SmtpPort)
                {
                    EnableSsl = _config.SmtpEnableSsl,
                    UseDefaultCredentials = false,
                    DeliveryMethod = SmtpDeliveryMethod.Network,
                    Timeout = 20000
                };

                if (!string.IsNullOrWhiteSpace(_config.SmtpUser) && !string.IsNullOrWhiteSpace(_config.SmtpPassword))
                {
                    smtp.Credentials = new NetworkCredential(_config.SmtpUser.Trim(), _config.SmtpPassword.Trim());
                }

                await smtp.SendMailAsync(message);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Excepción enviando correo a [{Destinatarios}]: {Mensaje}", resumenDestinatarios, ex.Message);
                return false;
            }
        }

        private static List<string> NormalizarDestinatarios(IEnumerable<string?> fuentes)
        {
            return fuentes
                .SelectMany(f => (f ?? string.Empty)
                    .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
                .Select(e => e.Trim())
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private async Task ActualizarEstadoGrupoAsync(IEnumerable<BE_AlertaColaCorreo> registros, bool enviado, string? errorMensaje)
        {
            string estado = enviado ? "ENVIADO" : "ERROR";
            foreach (var reg in registros)
            {
                await _notificacionDa.ActualizarEstadoCorreo(reg.IdCola, estado, errorMensaje);
            }
        }
    }
}
