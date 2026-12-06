"""Autorización OAuth de TFT obtenida del Riot Client local, solo en memoria."""

import base64
import json
import math
import os
from pathlib import Path
import re
import time
import warnings

import requests
from urllib3.exceptions import InsecureRequestWarning

from client_types import HTTP_TIMEOUT, Credentials, ClientError, canonical_uuid


CLIENT_ID = "teamfighttactics-client"
AUTHORIZATION_PATH = "/rso-auth/v1/authorization"
AUTHORIZATIONS_PATH = "/rso-auth/v2/authorizations"
TFT_AUTHORIZATION_PATH = AUTHORIZATIONS_PATH + "/" + CLIENT_ID
_JWT = re.compile(r"[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+")


def riot_client_lockfile():
    local = os.environ.get("LOCALAPPDATA") or Path.home() / "AppData" / "Local"
    return Path(local) / "Riot Games" / "Riot Client" / "Config" / "lockfile"


def read_lockfile(path):
    """Credenciales del lockfile (nombre:pid:puerto:clave:https), o None."""
    try:
        parts = Path(path).read_text(encoding="utf-8").strip().split(":")
    except (OSError, UnicodeError):
        return None
    if len(parts) != 5 or parts[4] != "https":
        return None
    try:
        port = int(parts[2])
    except ValueError:
        return None
    if not 1 <= port <= 65535 or not parts[3]:
        return None
    return Credentials(port, parts[3])


def _subject(value):
    canonical = canonical_uuid(value)
    if canonical is None or value.lower() != canonical:
        raise ClientError("data")
    return canonical


class RiotClientAuth:
    """Consulta la autorización TFT sin modificar la autorización primaria.

    get_token(cancelled) devuelve un token actual, nunca uno cacheado en disco.
    El único POST posible solicita la autorización del producto TFT cuando no
    existe; cada credencial local permite un intento durante la vida del objeto,
    incluso tras disconnect(). allow_authorization=False impide ese POST.
    """

    def __init__(self, session=None, lockfile=None, *, allow_authorization=True, clock=time.time):
        self.session = session if session is not None else requests.Session()
        self.session.trust_env = False
        self.session.verify = False  # Certificado local de Riot Client.
        # Riot Client guarda puerto y clave de su API local en este archivo
        # mientras está abierto. No hace falta leer procesos ni abrir PowerShell.
        self.lockfile = lockfile or riot_client_lockfile()
        self.credentials = None
        self.allow_authorization = allow_authorization
        self.clock = clock
        self._subject = None
        self._creation_attempts = set()

    @property
    def connected(self):
        return self.credentials is not None

    @property
    def subject(self):
        return self._subject

    @staticmethod
    def _check(cancelled):
        if cancelled.is_set():
            raise ClientError("cancelled")

    def _read_credentials(self):
        return read_lockfile(self.lockfile)

    def connect(self, cancelled):
        self._check(cancelled)
        credentials = self._read_credentials()
        if credentials is None:
            return False
        self.credentials = credentials
        self.session.auth = ("riot", credentials.token)
        try:
            data = self._request("GET", AUTHORIZATION_PATH, cancelled)
            self._check(cancelled)
            if not isinstance(data, dict):
                raise ClientError("data")
            self._subject = _subject(data.get("subject"))
        except ClientError:
            self.disconnect()
            raise
        return True

    def disconnect(self):
        self._subject = None
        self.credentials = None
        self.session.auth = None
        self.session.close()  # Libera las conexiones; la sesión se puede reutilizar.

    def close(self):
        self.disconnect()

    def _request(self, method, path, cancelled, *, allow_missing=False, json_body=True, request_body=None):
        self._check(cancelled)
        if not self.credentials:
            raise ClientError("connection")
        arguments = {"timeout": HTTP_TIMEOUT, "allow_redirects": False}
        if request_body is not None:
            arguments["json"] = request_body
        try:
            with warnings.catch_warnings():
                warnings.simplefilter("ignore", InsecureRequestWarning)
                response = self.session.request(
                    method, f"https://127.0.0.1:{self.credentials.port}{path}", **arguments)
        except requests.Timeout:
            raise ClientError("timeout") from None
        except requests.ConnectionError:
            raise ClientError("connection") from None
        except requests.RequestException:
            raise ClientError("http") from None
        try:
            if response.status_code == 404 and allow_missing:
                return None
            if response.status_code in (401, 403):
                raise ClientError("auth", response.status_code)
            if response.status_code not in (200, 204):
                raise ClientError("http", response.status_code)
            if not json_body:
                return None
            try:
                return response.json()
            except ValueError:
                raise ClientError("data") from None
        finally:
            response.close()

    def _read_token(self, cancelled):
        data = self._request("GET", TFT_AUTHORIZATION_PATH, cancelled, allow_missing=True)
        self._check(cancelled)
        if data is None:
            return None
        if not isinstance(data, dict) or not isinstance(data.get("type"), str):
            raise ClientError("data")
        if data["type"] != "authorized":
            if data["type"] in ("needs_authentication", "needs_reauthentication",
                                "needs_reauthorization", "unknown_authorization_response",
                                "refresh_failed"):
                return None
            raise ClientError("data")
        authorization = data.get("authorization")
        access = authorization.get("accessToken") if isinstance(authorization, dict) else None
        token = access.get("token") if isinstance(access, dict) else None
        if (not isinstance(token, str) or len(token) > 32768
                or _JWT.fullmatch(token) is None):
            raise ClientError("data")
        try:
            payload = token.split(".")[1]
            claims = json.loads(base64.urlsafe_b64decode(payload + "=" * (-len(payload) % 4)))
        except (ValueError, UnicodeError):
            raise ClientError("data") from None
        if not isinstance(claims, dict):
            raise ClientError("data")
        if claims.get("cid") != CLIENT_ID or _subject(claims.get("sub")) != self._subject:
            raise ClientError("auth")
        expires = claims.get("exp")
        if (isinstance(expires, bool) or not isinstance(expires, (int, float))
                or not math.isfinite(expires) or expires <= self.clock()):
            raise ClientError("auth")
        self._check(cancelled)
        return token

    def get_token(self, cancelled):
        self._check(cancelled)
        if not self.connected and not self.connect(cancelled):
            raise ClientError("connection")
        token = self._read_token(cancelled)
        if token is not None:
            return token
        self._check(cancelled)
        credentials = self.credentials
        if not self.allow_authorization or credentials in self._creation_attempts:
            raise ClientError("auth")
        self._creation_attempts.add(credentials)
        timeout = None
        try:
            self._request("POST", AUTHORIZATIONS_PATH, cancelled, json_body=False,
                          request_body={"clientId": CLIENT_ID, "keepAlive": False})
        except ClientError as error:
            if error.kind != "timeout":
                raise
            timeout = error
        self._check(cancelled)
        # Un timeout puede ocurrir después de crear la autorización. Consultar
        # antes de cualquier decisión; nunca repetir automáticamente el POST.
        token = self._read_token(cancelled)
        if token is None:
            raise timeout if timeout is not None else ClientError("auth")
        return token
