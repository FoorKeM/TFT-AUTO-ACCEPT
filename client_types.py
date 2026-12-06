"""Datos, errores y validaciones compartidos por los clientes de aceptación."""

from dataclasses import dataclass, field
import re
import uuid


HTTP_TIMEOUT = (1.0, 2.0)
# Membresías del propio jugador por producto, no el roster de una partida.
# El límite evita procesar una lista anómala.
MAX_MEMBERSHIPS = 64
RIOT_HOST = r"[a-z0-9-]+\.lol\.sgp\.pvp\.net"
UUID_PATTERN = r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}"
_UUID = re.compile(UUID_PATTERN)


class ClientError(Exception):
    """Error sanitizado: nunca incorpora credenciales ni respuestas completas."""

    def __init__(self, kind, status=None):
        self.kind, self.status = kind, status
        super().__init__(kind if status is None else f"{kind} (HTTP {status})")


@dataclass(frozen=True)
class Credentials:
    port: int
    token: str = field(repr=False)


@dataclass(frozen=True)
class ReadyCheck:
    state: str
    response: str
    timer: float | None = None

    @property
    def pending(self):
        return self.state == "InProgress" and self.response == "None"


def canonical_uuid(value):
    """UUID en minúsculas, o None si el valor no es un UUID."""
    if not isinstance(value, str) or not _UUID.fullmatch(value):
        return None
    return str(uuid.UUID(value))


def tft_parties(memberships, subject):
    """Parties TFT de la lista de membresías propia.

    Lanza ClientError si la lista es anómala o contiene a otro jugador.
    """
    if not isinstance(memberships, list) or len(memberships) > MAX_MEMBERSHIPS:
        raise ClientError("data")
    seen, found = set(), []
    for member in memberships:
        if not isinstance(member, dict):
            raise ClientError("data")
        member_id = canonical_uuid(member.get("puuid"))
        if member_id is None:
            raise ClientError("data")
        if member_id != subject:
            raise ClientError("auth")
        party = canonical_uuid(member.get("partyId"))
        product = member.get("partyProduct")
        if party is None or not isinstance(product, str) or not product or (product, party) in seen:
            raise ClientError("data")
        seen.add((product, party))
        if product == "tft":
            found.append(party)
    return found
