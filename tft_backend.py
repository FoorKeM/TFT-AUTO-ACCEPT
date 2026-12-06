"""HTTP remoto de TFT mediante un proveedor de token propio del juego.

El proveedor recibe la señal de cancelación y devuelve el token como str. La
obtención de la autorización, la confirmación pendiente y la deduplicación son
responsabilidades del adaptador; este módulo no obtiene ni crea autorizaciones.
"""

import re

import requests
from requests.adapters import HTTPAdapter

from client_types import HTTP_TIMEOUT, RIOT_HOST, ClientError, canonical_uuid, tft_parties


_HOST = re.compile(RIOT_HOST)


def _identity(value):
    canonical = canonical_uuid(value)
    if canonical is None:
        raise ClientError("data")
    return canonical


class TFTBackendClient:
    def __init__(self, host, subject, token_provider, *, session_factory=requests.Session,
                 membership_provider=None):
        # Validar antes de construir una sesión o tocar la red.
        if not isinstance(host, str) or not _HOST.fullmatch(host):
            raise ClientError("data")
        self.subject = _identity(subject)
        self.host = host
        self.token_provider = token_provider
        # Devuelve (puuid, partyId) o None. Se usa si falla el GET del jugador.
        self.membership_provider = membership_provider
        self.session = session_factory()
        self.session.trust_env = False
        self.session.verify = True
        self.session.auth = None
        self.session.proxies = {}
        self.session.headers = {"Accept": "application/json"}
        self.session.mount("https://", HTTPAdapter(max_retries=0))
        self.closed = False
        # El GET del jugador ya respondió PARTY_NOT_FOUND con esta conexión.
        self.party_missing = False

    @staticmethod
    def _check(cancelled):
        if cancelled.is_set():
            raise ClientError("cancelled")

    def _token(self, cancelled):
        self._check(cancelled)
        if self.closed:
            raise ClientError("connection")
        token = self.token_provider(cancelled)
        self._check(cancelled)
        if (not isinstance(token, str) or not token or len(token) > 32768
                or any(character.isspace() for character in token)):
            raise ClientError("auth")
        return token

    def _request(self, method, path, token, cancelled, *, body=None):
        self._check(cancelled)
        if self.closed:
            raise ClientError("connection")
        arguments = {
            "headers": {"Authorization": "Bearer " + token},
            "timeout": HTTP_TIMEOUT,
            "allow_redirects": False,
            "verify": True,
        }
        if body is not None:
            arguments["json"] = body
        try:
            response = self.session.request(method, "https://" + self.host + path, **arguments)
        except requests.Timeout:
            self._check(cancelled)
            raise ClientError("timeout") from None
        except requests.ConnectionError:
            self._check(cancelled)
            raise ClientError("connection") from None
        except requests.RequestException:
            self._check(cancelled)
            raise ClientError("http") from None
        try:
            self._check(cancelled)
            status = response.status_code
            if status in (401, 403):
                raise ClientError("auth", status)
            if method == "GET" and status == 404:
                raise ClientError("data", status)
            if method == "GET" and status == 400 and self._error_code(response) == "PARTY_NOT_FOUND":
                raise ClientError("party_missing", status)
            if status not in ((200,) if method == "GET" else (200, 204)):
                raise ClientError("http", status)
        except ClientError:
            response.close()
            raise
        return response

    @staticmethod
    def _error_code(response):
        try:
            data = response.json()
        except ValueError:
            return None
        code = data.get("errorCode") if isinstance(data, dict) else None
        return code if isinstance(code, str) else None

    def _verify_membership(self, token, cancelled):
        # Con el cliente nuevo el GET del jugador puede dar PARTY_NOT_FOUND
        # aunque haya party TFT. Se usa la party del registro y se comprueba
        # con el mismo token.
        membership = self.membership_provider() if self.membership_provider is not None else None
        self._check(cancelled)
        if membership is None:
            raise ClientError("http", 400)
        if not isinstance(membership, tuple) or len(membership) != 2:
            raise ClientError("data")
        if _identity(membership[0]) != self.subject:
            raise ClientError("auth")
        party = _identity(membership[1])
        try:
            response = self._request("GET", "/parties-ledge/v1/parties/" + party + "/restrictions",
                                     token, cancelled)
        except ClientError as error:
            if error.kind == "party_missing":
                raise ClientError("http", 400) from None
            raise
        try:
            data = response.json()
        except ValueError:
            raise ClientError("data") from None
        finally:
            response.close()
        self._check(cancelled)
        if not isinstance(data, dict) or "availableQueueIds" not in data:
            raise ClientError("data")
        return {"puuid": self.subject, "parties": [
            {"puuid": self.subject, "partyId": party, "partyProduct": "tft"},
        ]}

    def _read_player(self, token, cancelled):
        if self.party_missing:
            # Evitar repetir un GET que ya se sabe que falla.
            try:
                return self._verify_membership(token, cancelled)
            except ClientError:
                self.party_missing = False
                raise
        try:
            response = self._request("GET", "/parties-ledge/v1/players/" + self.subject, token, cancelled)
        except ClientError as error:
            if error.kind != "party_missing":
                raise
            self.party_missing = True
            return self._verify_membership(token, cancelled)
        try:
            player = response.json()
        except ValueError:
            raise ClientError("data") from None
        finally:
            response.close()
        self._check(cancelled)
        if not isinstance(player, dict):
            raise ClientError("data")
        if _identity(player.get("puuid")) != self.subject:
            raise ClientError("auth")
        # Con RSO, currentParty puede seleccionar LoL aunque la cuenta tenga
        # una membresía TFT activa. Validar esa membresía sin presentar la
        # party de LoL como si fuera la de TFT.
        if "parties" in player and tft_parties(player["parties"], self.subject):
            return player
        # Compatibilidad con respuestas GAPS/anteriores que acreditan TFT en
        # currentParty. Aquí sí se exige product=tft y presencia propia.
        party = player.get("currentParty")
        if not isinstance(party, dict):
            raise ClientError("data")
        _identity(party.get("partyId"))
        if party.get("product") != "tft":
            raise ClientError("auth")
        members = party.get("players")
        if not isinstance(members, list) or not members:
            raise ClientError("data")
        identities = []
        for member in members:
            if isinstance(member, str):
                value = member
            elif isinstance(member, dict):
                value = next((member[key] for key in ("puuid", "playerId", "id") if key in member), None)
            else:
                raise ClientError("data")
            identities.append(_identity(value))
        if len(set(identities)) != len(identities):
            raise ClientError("data")
        if self.subject not in identities:
            raise ClientError("auth")
        return player

    def read_player(self, cancelled):
        return self._read_player(self._token(cancelled), cancelled)

    def accept(self, cancelled, *, before_post=None):
        token = self._token(cancelled)
        # Un mismo token debe acreditar la cuenta y el contexto TFT antes del envío.
        self._read_player(token, cancelled)
        self._check(cancelled)
        if before_post is not None and not before_post():
            raise ClientError("cancelled")
        self._check(cancelled)
        response = self._request("POST", "/team-builder-ledge/v3/indicateAfkReadiness", token, cancelled, body={
            "additionalInventoryJWT": "",
            "afkReady": True,
            "initialSpellIds": [],
            "lastSelectedSkinIdByChampionId": {},
            "simplifiedInventoryJWT": "",
        })
        response.close()

    def close(self):
        if not self.closed:
            self.closed = True
            self.session.close()
