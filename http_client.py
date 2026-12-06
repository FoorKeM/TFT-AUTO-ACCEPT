"""HTTPS mínimo con la biblioteca estándar.

No usa proxies, no sigue redirecciones y no reintenta. Mantiene una conexión
abierta por host y la usa únicamente el hilo trabajador.
"""

import base64
import http.client
import json as json_module
import select
import ssl
from urllib.parse import urlsplit

from client_types import HTTP_TIMEOUT


MAX_BODY = 1024 * 1024  # Las respuestas útiles ocupan unos pocos KB.


class HttpError(Exception):
    pass


class HttpTimeout(HttpError):
    pass


class HttpConnectionError(HttpError):
    pass


class Response:
    def __init__(self, status_code, body):
        self.status_code = status_code
        self.body = body

    def json(self):
        return json_module.loads(self.body)  # ValueError si no es JSON.

    def close(self):
        self.body = b""


def _unverified_context():
    # Riot Client usa un certificado propio en 127.0.0.1.
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.check_hostname = False
    context.verify_mode = ssl.CERT_NONE
    return context


def _dropped(sock):
    # Una conexión inactiva que ya es legible la cerró el servidor.
    try:
        return bool(select.select([sock], [], [], 0)[0])
    except (OSError, ValueError):
        return True


class HttpsSession:
    def __init__(self, *, verify=True, timeout=HTTP_TIMEOUT):
        self.verify = verify
        self.context = ssl.create_default_context() if verify else _unverified_context()
        self.connect_timeout, self.read_timeout = timeout
        self.auth = None  # (usuario, clave) para autenticación básica.
        self.headers = {"Accept": "application/json"}
        self.connections = {}

    def _connection(self, host, port):
        connection = self.connections.get((host, port))
        if connection is not None and connection.sock is not None and _dropped(connection.sock):
            connection.close()
        if connection is None:
            connection = http.client.HTTPSConnection(
                host, port, timeout=self.connect_timeout, context=self.context)
            self.connections[(host, port)] = connection
        if connection.sock is None:
            connection.connect()
        connection.sock.settimeout(self.read_timeout)
        return connection

    def request(self, method, url, *, headers=None, json=None):
        parts = urlsplit(url)
        if parts.scheme != "https" or not parts.hostname:
            raise HttpError("URL no válida")
        host, port = parts.hostname, parts.port or 443
        path = parts.path + ("?" + parts.query if parts.query else "")
        all_headers = dict(self.headers)
        if self.auth is not None:
            credentials = f"{self.auth[0]}:{self.auth[1]}".encode()
            all_headers["Authorization"] = "Basic " + base64.b64encode(credentials).decode()
        all_headers.update(headers or {})
        body = None
        if json is not None:
            body = json_module.dumps(json).encode()
            all_headers["Content-Type"] = "application/json"
        connection = None
        try:
            connection = self._connection(host, port)
            connection.request(method, path, body=body, headers=all_headers)
            response = connection.getresponse()
            data = response.read(MAX_BODY + 1)
        except TimeoutError:
            self._discard(host, port)
            raise HttpTimeout() from None
        except (OSError, http.client.HTTPException):
            self._discard(host, port)
            raise HttpConnectionError() from None
        if len(data) > MAX_BODY or response.will_close:
            self._discard(host, port)
            if len(data) > MAX_BODY:
                raise HttpError("Respuesta demasiado grande")
        return Response(response.status, data)

    def _discard(self, host, port):
        connection = self.connections.pop((host, port), None)
        if connection is not None:
            connection.close()

    def close(self):
        for connection in self.connections.values():
            connection.close()
        self.connections.clear()
