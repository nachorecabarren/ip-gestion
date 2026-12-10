# Prompt para Claude en Chrome: dominio + Resend para iP Gestión

Dominio elegido: **`ipgestion.app`**, registrado en **Cloudflare Registrar**. Así el DNS queda en Cloudflare desde el principio y no hace falta pasar por nic.ar, Clave Fiscal ni delegación.
Si `ipgestion.app` ya no está disponible, usá el primero libre de esta lista, en este orden: `ipgestionapp.com` → `ipgestion.io` → `gestionip.com.ar` (este último solo en nic.ar).

Copiá todo lo que está debajo de la línea en Claude en Chrome.

---

Necesito que los emails de mi app **iP Gestión** (comprobantes de venta, aviso de "equipo listo" e invitaciones) les lleguen a cualquier destinatario. Hoy la app usa Resend con el remitente de prueba `onboarding@resend.dev`, que solo entrega a la casilla dueña de la cuenta. Para arreglarlo hay que registrar el dominio `ipgestion.app` en Cloudflare y verificarlo en Resend.

**Reglas:**
- **No pagues nada y no ingreses datos de tarjeta.** Cuando haya que pagar, iniciar sesión o completar datos personales de contacto, frená y pedime que lo haga yo.
- No borres ni cambies registros DNS que no sean los de este prompt.
- No me muestres las API keys completas en el chat.
- Si algo no coincide con lo que describo (un menú con otro nombre, un error), anotá el texto exacto y preguntame antes de seguir.

## Paso 1: Registrar el dominio en Cloudflare
1. Entrá a https://dash.cloudflare.com. Si no tengo sesión iniciada, pedime que la inicie.
2. Andá a **Domain Registration → Register Domains** y buscá `ipgestion.app`.
3. Si no está disponible, probá en este orden: `ipgestionapp.com`, `ipgestion.io`. Decime cuál está libre y su precio anual, y esperá a que te confirme antes de seguir.
4. Si está disponible, anotá el precio anual y pedime que complete los datos de contacto y el pago. Dejá activada la renovación automática y la privacidad del WHOIS (vienen así por defecto). Esperá a que te confirme.
5. Una vez registrado, verificá que el dominio aparezca en la cuenta como sitio **Active** en el plan **Free**. Cloudflare crea la zona DNS solo, así que no hay que tocar nameservers.

> En adelante, `<DOMINIO>` es el dominio que quedó registrado.

## Paso 2: Agregar el dominio en Resend
1. Entrá a https://resend.com/domains (misma cuenta que se usó para Aloja).
2. "Add Domain" → `<DOMINIO>`. Región: **São Paulo (sa-east-1)** si está disponible; si no, la que venga por defecto.
3. Si Resend ofrece configurar Cloudflare automáticamente ("Auto configure" o similar), usalo y autorizalo solo para `<DOMINIO>`. Si no, para cada registro que muestre (DKIM `resend._domainkey`, MX y TXT/SPF del subdominio `send`), en Cloudflare → `<DOMINIO>` → DNS → Records → "Add record":
   - Copiá exactamente tipo, nombre, valor y prioridad (en el MX).
   - **Proxy status: DNS only (nube gris).** Esto es obligatorio.
4. Agregá también este registro de DMARC en Cloudflare:
   - Tipo `TXT`, nombre `_dmarc`, valor `v=DMARC1; p=none;`
5. En Resend tocá "Verify DNS Records". Si queda en "Pending", revisalo cada tanto durante hasta 1 hora. Si después de eso sigue en "Pending", anotá qué registros están en rojo.

## Paso 3: Rotar la API key de Resend
La key actual quedó publicada en un repositorio público de GitHub, así que hay que reemplazarla.
1. En https://resend.com/api-keys, creá una key nueva:
   - Nombre: `ipgestion-api-prod`
   - Permiso: **Sending access**
   - Dominio: `<DOMINIO>`
2. **No la copies al chat.** Avisame cuando esté creada para que la copie yo.
3. Cuando te confirme que la copié, **borrá la key vieja**: la que empieza con `re_AHzA` (si tiene un nombre de iP Gestión, es esa). Si no estás seguro de cuál es, frená y preguntame.

## Al terminar, pasame este resumen:
- Dominio registrado: cuál, precio anual y vencimiento
- Estado en Cloudflare: Active / Pending
- Estado en Resend: Verified / Pending (y qué registros fallan, si hay)
- Key nueva creada: sí/no. Key vieja borrada: sí/no
- Cualquier problema, con el texto exacto del error

---

## Después (en VS Code, con Claude Code)
Cuando Resend diga **Verified**, volvé a VS Code, iniciá sesión con `fly auth login` y decile a Claude Code:

> Dominio de Resend verificado: `<DOMINIO>`. Configurá los secrets en Fly, rotá el JWT y desplegá.

Lo que va a hacer (como referencia; la API key la pegás vos):
```bash
fly secrets set -a ipgestion-api \
  Resend__ApiKey='re_NUEVA_KEY' \
  Resend__From='iP Gestión <no-reply@<DOMINIO>>' \
  Resend__ReplyTo='<tu email de contacto>' \
  Jwt__Secret="$(openssl rand -base64 48)"
fly deploy
```
Si cambia `Jwt__Secret`, todos los usuarios tienen que volver a iniciar sesión una vez.
Para desarrollo local, pegá la key nueva en `backend/src/IpGestion.API/appsettings.Development.json`. Ese archivo no se sube a git.

Más adelante, el mismo dominio sirve para el frontend (por ejemplo `app.<DOMINIO>`) y para el backend (`api.<DOMINIO>`), con un registro CNAME a Fly en Cloudflare.
