"""Estado del cliente TFT independiente a partir de su registro local.

No interpreta chat ni datos de la partida. Solo admite eventos del subsistema
de lobby y lee los bytes nuevos; las líneas completas no se guardan ni registran.
"""

from datetime import datetime, timezone
import json
import logging
from pathlib import Path
import re
import time
import uuid

from client_types import ReadyCheck
from windows_process import DirectoryChangeWait


LOG = logging.getLogger("tft_auto_accept")
READY_MAX_AGE = 10.0
GAME_RECHECK = 15.0
MAX_BOOTSTRAP_BYTES = 16 * 1024 * 1024
MAX_PARTY_PAYLOAD = 256 * 1024
MAX_MEMBERSHIPS = 64
EVENT = re.compile(
    r"^\[(?P<time>\d{4}\.\d{2}\.\d{2}-\d{2}\.\d{2}\.\d{2}:\d{3})\]"
    r"\[\s*\d+\]TFT: \[(?:Standalone|Client)\] TFTLobbySubsystem_\d+: (?P<message>.*)$"
)
# Notificación del servicio de parties que el propio juego recibe por RMS. Se
# usa solo para conocer la membresía TFT propia; el payload no se conserva.
PARTY_MARKER = b"resource 'parties/v1/notifications/tft'"
PARTY_EVENT = re.compile(
    r"^\[[0-9.:-]+\]\[\s*\d+\]RGIOPRms: Received RMS message ID '[^']*' for resource "
    r"'parties/v1/notifications/tft' service 'Parties' payload '(?P<payload>\{.*\})'$"
)
# Estado del emparejamiento que el servidor envía al juego por RMS. Tras una
# aceptación, el servidor marca afkReady o avanza la misma partida (contextId)
# a CHAMPION_SELECT; eso confirma la aceptación aunque el modal de TFT no
# cambie. Solo se conservan la fase y el contextId, nunca el payload.
MATCH_MARKER = b"resource 'teambuilder/v1/tbdGameDtoV1/tft'"
MATCH_EVENT = re.compile(
    r"^\[[0-9.:-]+\]\[\s*\d+\]RGIOPRms: Received RMS message ID '[^']*' for resource "
    r"'teambuilder/v1/tbdGameDtoV1/tft' service 'teambuilder' payload '(?P<payload>\{.*\})'$"
)
CONFIRMED_PHASES = frozenset(("CHAMPION_SELECT",))
_UUID = re.compile(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}")


def _uuid(value):
    if not isinstance(value, str) or not _UUID.fullmatch(value):
        return None
    try:
        return str(uuid.UUID(value))
    except ValueError:
        return None


def tft_membership(payload):
    """Devuelve (puuid, partyId) de la única membresía TFT propia, o None.

    Falla cerrado: datos anómalos, miembros ajenos en parties[], duplicados o
    una currentParty TFT distinta invalidan la membresía.
    """
    player = payload.get("player") if isinstance(payload, dict) else None
    if not isinstance(player, dict):
        return None
    own = _uuid(player.get("puuid"))
    memberships = player.get("parties")
    if own is None or not isinstance(memberships, list) or len(memberships) > MAX_MEMBERSHIPS:
        return None
    seen, found = set(), set()
    for member in memberships:
        if not isinstance(member, dict) or _uuid(member.get("puuid")) != own:
            return None
        party = _uuid(member.get("partyId"))
        product = member.get("partyProduct")
        if party is None or not isinstance(product, str) or not product or (product, party) in seen:
            return None
        seen.add((product, party))
        if product == "tft":
            found.add(party)
    if len(found) != 1:
        return None
    party = found.pop()
    current = player.get("currentParty")
    if isinstance(current, dict) and current.get("product") == "tft" and _uuid(current.get("partyId")) != party:
        return None
    return own, party


class TFTLog:
    def __init__(self, path, *, clock=time.time):
        self.path, self.clock = Path(path), clock
        self.identity = None
        self.offset = 0
        self.partial = b""
        self.phase = "None"
        self.check_id = None
        self.found_at = None
        self.response = "None"
        self.generation = 0
        self.last_accepted_id = None
        # Pertenece al archivo del registro, no al estado del lobby: reset()
        # no la borra. Solo se reinicia con un archivo nuevo.
        self.tft_membership = None
        # contextId del último AFK_CHECK del servidor y del aviso actual.
        # server_confirmed_id sobrevive a reset(): la partida empieza enseguida
        # y la interfaz debe poder mostrar la confirmación del aviso aceptado.
        self.afk_context = self.check_context = None
        self.server_confirmed_id = None

    def reset(self):
        self.phase = "None"
        self.check_id = self.found_at = None
        self.response = "None"

    def poll(self, cancelled=None):
        stat = self.path.stat()
        identity = (stat.st_dev, stat.st_ino)
        if identity != self.identity or stat.st_size < self.offset:
            self.reset()
            self.last_accepted_id = None
            self.tft_membership = None
            self.afk_context = self.check_context = self.server_confirmed_id = None
            self.generation += 1
            self.identity = identity
            self.offset = max(0, stat.st_size - MAX_BOOTSTRAP_BYTES)
            self.partial = b""
        with self.path.open("rb") as stream:
            stream.seek(self.offset)
            # Inicializar desde una cola acotada. Una primera línea incompleta
            # no puede satisfacer la expresión de evento anclada al comienzo.
            while True:
                if cancelled is not None and cancelled.is_set():
                    return
                block = stream.read(65536)
                if not block:
                    break
                self.offset += len(block)
                lines = (self.partial + block).split(b"\n")
                self.partial = lines.pop()
                if len(self.partial) > 65536:
                    self.partial = b""  # No acumular respuestas JSON enormes.
                for raw in lines:
                    if b"TFTLobbySubsystem_" in raw:
                        self.consume(raw.decode("utf-8", errors="replace").rstrip("\r"))
                    elif PARTY_MARKER in raw:
                        self.consume_party(raw.decode("utf-8", errors="replace").rstrip("\r"))
                    elif MATCH_MARKER in raw:
                        self.consume_match(raw.decode("utf-8", errors="replace").rstrip("\r"))

    def consume_match(self, line):
        if len(line) > MAX_PARTY_PAYLOAD:
            return
        match = MATCH_EVENT.fullmatch(line)
        if match is None:
            return
        try:
            payload = json.loads(match["payload"])
        except ValueError:
            return
        if not isinstance(payload, dict):
            return
        phase, context = payload.get("phaseName"), _uuid(payload.get("contextId"))
        if not isinstance(phase, str) or context is None:
            return
        if phase == "AFK_CHECK":
            state = payload.get("afkCheckState")
            if isinstance(state, dict) and state.get("afkReady") is True:
                self._server_confirmed(context)
            else:
                # Puede llegar antes o después de la línea del lobby.
                self.afk_context = context
                if self.phase == "ReadyCheck" and self.response == "None":
                    self.check_context = context
        elif phase in CONFIRMED_PHASES:
            self._server_confirmed(context)

    def _server_confirmed(self, context):
        if (self.phase == "ReadyCheck" and self.check_id is not None
                and self.check_context is not None and context == self.check_context):
            self.server_confirmed_id = self.check_id

    def consume_party(self, line):
        if len(line) > MAX_PARTY_PAYLOAD:
            self.tft_membership = None
            return
        match = PARTY_EVENT.fullmatch(line)
        if match is None:
            return
        try:
            payload = json.loads(match["payload"])
        except ValueError:
            payload = None
        self.tft_membership = tft_membership(payload)

    def consume(self, line):
        match = EVENT.fullmatch(line)
        if match is None:
            return
        try:
            stamp = datetime.strptime(match["time"], "%Y.%m.%d-%H.%M.%S:%f").replace(
                tzinfo=timezone.utc,
            ).timestamp()
        except ValueError:
            return
        message = match["message"]
        state = re.fullmatch(r"Entering LobbyState\[ETFTLobbyState::([A-Za-z]+)\]", message)
        if state:
            self.reset()
            self.phase = {
                "Frontend": "Lobby", "SoloMode": "Lobby", "PartyMode": "Lobby",
                "Matchmaking": "Matchmaking", "InGame": "InProgress",
                "EndOfGameInterstitial": "EndOfGame", "EndOfGameSummary": "EndOfGame",
            }.get(state[1], "None")
        elif message.startswith("Joining game server at Host["):
            self.reset()
            self.phase = "InProgress"
        elif re.fullmatch(r"Matchmaking Update\[MATCHMAKING\] for PlayerId\[\d+\]", message):
            self.reset()
            self.phase = "Matchmaking"
        elif (re.fullmatch(r"Matchmaking Update\[AFK_CHECK\] for PlayerId\[\d+\]", message)
              or message == "Match found, showing AFK Check Modal"):
            if self.phase == "InProgress":
                return
            if self.phase != "ReadyCheck" or self.found_at is None or stamp - self.found_at > READY_MAX_AGE:
                self.phase, self.response = "ReadyCheck", "None"
                self.found_at = stamp
                self.check_id = (self.generation, stamp)
                self.check_context = self.afk_context
        elif message == "Accepted match" and self.phase == "ReadyCheck":
            self.response = "Accepted"
            self.last_accepted_id = self.check_id
        elif message in ("Declined match", "Rejected match") and self.phase == "ReadyCheck":
            self.response = "Declined"
        elif re.fullmatch(r"Matchmaking Update\[\] for PlayerId\[\d+\]", message):
            if self.phase in ("ReadyCheck", "Matchmaking"):
                self.reset()
                self.phase = "Lobby"

    def ready(self):
        if self.phase != "ReadyCheck" or self.found_at is None:
            return None
        age = self.clock() - self.found_at
        if not 0 <= age < READY_MAX_AGE:
            return None
        return ReadyCheck("InProgress", self.response, age)


class TFTGameWait:
    """Espera cambios del lobby o el cierre del cliente mediante Windows."""

    def __init__(self, reader, process_id, *, wait_factory=DirectoryChangeWait):
        self.reader = reader
        # Armar ANTES de leer evita perder una transición ocurrida entre la
        # última consulta y el comienzo de la espera.
        self.native = wait_factory(reader.path.parent, process_id)

    def wait(self):
        rechecked = False
        while True:
            self.native.arm()
            self.reader.poll()
            if self.reader.phase != "InProgress":
                if rechecked:
                    # Evidencia para diagnosticar avisos nativos perdidos.
                    LOG.warning("Pausa: fin de partida detectado por relectura local")
                return True
            # Red de seguridad local (sin red): si no llega ningún aviso de
            # Windows, releer el registro cada GAME_RECHECK segundos.
            if self.native.wait(timeout=GAME_RECHECK):
                rechecked = False
                continue
            if self.native.process_exited:
                self.reader.reset()
                return True
            if getattr(self.native, "timed_out", False) is True:
                rechecked = True
                continue
            return False

    def cancel(self):
        self.native.cancel()

    def close(self):
        self.native.close()
