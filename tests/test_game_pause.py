"""Pausa durante la partida con esperas simuladas."""

import threading
import unittest
from unittest.mock import Mock

from test_auto_accept import AutoAcceptApp, Clock, FakeClient, SimulatedEvent, module
from client_types import ReadyCheck


class FakeWait:
    def __init__(self, effect=None):
        self.effect = effect
        self.entered = threading.Event()
        self.released = threading.Event()
        self.closed = False
        self.cancelled = False

    def wait(self):
        self.entered.set()
        if self.effect:
            self.effect()
        else:
            self.released.wait(3)
        return not self.cancelled

    def cancel(self):
        self.cancelled = True
        self.released.set()

    def close(self):
        self.closed = True


class GamePauseTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()
        self.client = FakeClient(self.clock)
        self.find = Mock(return_value=None)
        self.app = AutoAcceptApp(None, clock=self.clock, game_wait_factory=self.find, start_worker=False)
        self.activation = self.app.activate()
        self.activation.cancelled = SimulatedEvent(self.clock)

    def test_already_running_game_has_no_client_reads_and_resumes_with_fresh_delay(self):
        def playing():
            self.assertEqual(self.client.reads, 0)
            self.assertEqual(self.client.accepts, [])
            self.assertEqual(self.activation.cancelled.waits, [])
            self.assertTrue(self.app.is_active)
            self.clock.now = 600
            self.activation.cancelled.stop_at = 603
        waiter = FakeWait(playing)
        self.find.side_effect = [waiter, None]
        self.app._run_activation(self.client, self.activation)
        self.assertEqual(self.client.accepts, [601])
        self.assertEqual(self.client.disconnects, 1)
        self.assertTrue(waiter.closed)
        self.assertIsNone(self.activation.game_wait)

    def test_game_launch_after_acceptance_pauses_then_accepts_new_confirmation(self):
        self.client.phase_effect = lambda: "InProgress" if 2 <= self.clock.now < 600 else "ReadyCheck"
        self.client.ready = lambda: ReadyCheck("InProgress", "None", None)
        def playing():
            self.assertEqual(self.client.accepts, [1])
            self.clock.now = 600
            self.activation.cancelled.stop_at = 603
        waiter = FakeWait(playing)
        self.find.side_effect = [None, waiter, None]
        self.app._run_activation(self.client, self.activation)
        self.assertEqual(self.client.accepts, [1, 601])
        self.assertTrue(waiter.closed)

    def texts(self):
        return [message[1] for message in list(self.app.messages.queue)]

    def test_bot_acceptance_reports_server_confirmation_then_keeps_it_while_paused(self):
        self.client.accept_confirmed = lambda: self.clock.now >= 1.5
        self.client.phase_effect = lambda: "InProgress" if 2.5 <= self.clock.now < 600 else "ReadyCheck"
        self.client.ready = lambda: ReadyCheck("InProgress", "None", None)
        waiter = FakeWait(self.app.deactivate)
        self.find.side_effect = [None, waiter]
        with self.assertLogs("tft_auto_accept", level="INFO") as logs:
            self.app._run_activation(self.client, self.activation)
        self.assertEqual(self.client.accepts, [1])
        texts = self.texts()
        sent = texts.index(module.ACCEPT_SENT_MESSAGE)
        confirmed = texts.index(module.SERVER_CONFIRMED_MESSAGE)
        paused = texts.index(module.GAME_ACCEPTED_PAUSED_MESSAGE)
        self.assertLess(sent, confirmed)
        self.assertLess(confirmed, paused)
        self.assertNotIn(module.GAME_PAUSED_MESSAGE, texts)
        self.assertEqual(sum("confirmada por el servidor" in line for line in logs.output), 1)

    def test_confirmation_seen_only_at_game_start_still_marks_pause(self):
        self.client.accept_confirmed = lambda: self.clock.now >= 2
        self.client.phase_effect = lambda: "InProgress" if 1.4 <= self.clock.now < 600 else "ReadyCheck"
        self.client.ready = lambda: ReadyCheck("InProgress", "None", None)
        waiter = FakeWait(self.app.deactivate)
        calls = [None, waiter]
        def find():
            item = calls.pop(0)
            if item is waiter:  # El servidor confirma justo al empezar la partida.
                self.clock.now = max(self.clock.now, 2)
            return item
        self.find.side_effect = find
        self.app._run_activation(self.client, self.activation)
        self.assertIn(module.GAME_ACCEPTED_PAUSED_MESSAGE, self.texts())

    def test_manual_unconfirmed_or_unknown_acceptance_keeps_previous_messages(self):
        cases = (("manual", lambda: True, "Accepted"), ("pending", lambda: False, "None"),
                 ("unknown", None, "None"))
        for name, confirmed, response in cases:
            with self.subTest(name=name):
                self.setUp()
                if confirmed is not None:
                    self.client.accept_confirmed = confirmed
                self.client.phase_effect = lambda: "InProgress" if 2.5 <= self.clock.now < 600 else "ReadyCheck"
                self.client.ready = lambda: ReadyCheck("InProgress", response, None)
                waiter = FakeWait(self.app.deactivate)
                self.find.side_effect = [None, waiter]
                self.app._run_activation(self.client, self.activation)
                texts = self.texts()
                self.assertNotIn(module.SERVER_CONFIRMED_MESSAGE, texts)
                self.assertNotIn(module.GAME_ACCEPTED_PAUSED_MESSAGE, texts)
                self.assertIn(module.GAME_PAUSED_MESSAGE, texts)
                expected = module.ACCEPT_SENT_MESSAGE if name == "pending" else module.ACCEPTED_MESSAGE
                self.assertIn(expected, texts)

    def requeue_case(self, confirmed=lambda: False, response="None", stop=8):
        self.client.accept_confirmed = confirmed
        # Aviso de 10 s en TFT: caduca antes de que el servidor vuelva a la cola.
        self.client.phase_effect = lambda: "ReadyCheck" if self.clock.now < 4 else "Matchmaking"
        self.client.ready = lambda: (ReadyCheck("InProgress", response, None)
                                     if self.clock.now < 3 else None)
        self.activation.cancelled.stop_at = stop
        self.app._run_activation(self.client, self.activation)
        return self.texts()

    def test_requeue_after_unconfirmed_bot_acceptance_is_reported(self):
        with self.assertLogs("tft_auto_accept", level="INFO") as logs:
            texts = self.requeue_case()
        self.assertEqual(self.client.accepts, [1])
        self.assertIn(module.REQUEUED_MESSAGE, texts)
        self.assertNotIn(module.PHASE_MESSAGES["Matchmaking"][0], texts)
        self.assertEqual(sum("Vuelta a la cola" in line for line in logs.output), 1)

    def test_requeue_message_ends_with_next_confirmation_or_lobby(self):
        self.client.accept_confirmed = lambda: False
        phases = lambda: ("ReadyCheck" if self.clock.now < 4 else "Matchmaking" if self.clock.now < 6
                          else "Lobby")
        self.client.phase_effect = phases
        self.client.ready = lambda: (ReadyCheck("InProgress", "None", None)
                                     if self.clock.now < 3 else None)
        self.activation.cancelled.stop_at = 9
        self.app._run_activation(self.client, self.activation)
        texts = self.texts()
        self.assertLess(texts.index(module.REQUEUED_MESSAGE), texts.index(module.PHASE_MESSAGES["Lobby"][0]))
        self.assertFalse(self.app.requeued)
        self.assertFalse(self.app.unconfirmed_send)

    def test_confirmed_or_manual_acceptance_never_reports_requeue(self):
        for name, confirmed, response in (("confirmed", lambda: True, "None"),
                                          ("manual", lambda: False, "Accepted")):
            with self.subTest(name=name):
                self.setUp()
                texts = self.requeue_case(confirmed, response)
                self.assertNotIn(module.REQUEUED_MESSAGE, texts)
                self.assertIn(module.PHASE_MESSAGES["Matchmaking"][0], texts)

    def test_game_phase_waits_until_process_exits(self):
        self.client.phase = "InProgress"
        waiter = FakeWait(self.app.deactivate)
        self.find.side_effect = [None, waiter]
        self.app._run_activation(self.client, self.activation)
        self.assertEqual(self.client.reads, 1)
        self.assertEqual(self.client.accepts, [])
        self.assertTrue(waiter.cancelled)
        self.assertTrue(waiter.closed)
        self.assertFalse(self.app.is_active)

    def test_disabled_never_discovers_a_game(self):
        self.app.deactivate()
        self.app._run_activation(self.client, self.activation)
        self.find.assert_not_called()
        self.assertEqual(self.client.reads, 0)

    def test_disable_before_wait_registration_cannot_leave_a_blocked_worker(self):
        waiter = FakeWait()
        def discover():
            self.app.deactivate()
            return waiter
        self.find.side_effect = discover
        self.app._run_activation(self.client, self.activation)
        self.assertFalse(waiter.entered.is_set())
        self.assertTrue(waiter.closed)
        self.assertEqual(self.client.reads, 0)

    def test_disable_during_game_prevents_resume_and_discards_pause_message(self):
        waiter = FakeWait(lambda: self.app.set_active(False))
        self.find.return_value = waiter
        self.app._run_activation(self.client, self.activation)
        self.app._drain_messages()
        self.assertEqual(self.app.last_displayed, ("Desactivado", "gray"))
        self.assertFalse(self.app.is_active)
        self.assertTrue(waiter.cancelled)
        self.assertTrue(waiter.closed)
        self.assertEqual(self.client.reads, 0)

    def test_rapid_reactivation_cancels_old_wait_and_pauses_new_activation(self):
        next_activation = []
        waiter = FakeWait(lambda: next_activation.append(self.app.activate()))
        self.find.return_value = waiter
        self.app._run_activation(self.client, self.activation)
        self.assertTrue(waiter.cancelled)
        self.assertTrue(waiter.closed)
        self.assertEqual(self.client.reads, 0)
        second = FakeWait(self.app.deactivate)
        self.find.return_value = second
        self.app._run_activation(self.client, next_activation[0])
        self.assertTrue(second.entered.is_set())
        self.assertTrue(second.cancelled)
        self.assertEqual(self.client.reads, 0)

    def test_close_interrupts_real_worker_wait_and_cannot_resume(self):
        waiter = FakeWait()
        app = AutoAcceptApp(None, client_factory=lambda: self.client, game_wait_factory=lambda: waiter)
        try:
            app.activate()
            self.assertTrue(waiter.entered.wait(2))
            self.assertEqual(self.client.reads, 0)
        finally:
            app.close()
            app.wait_closed()
        self.assertFalse(app.worker.is_alive())
        self.assertTrue(waiter.closed)
        self.assertTrue(self.client.closed)
        self.assertEqual(self.client.accepts, [])

    def test_process_restart_is_checked_before_any_client_request(self):
        first = FakeWait(lambda: None)
        second = FakeWait(self.app.deactivate)
        self.find.side_effect = [first, second]
        self.app._run_activation(self.client, self.activation)
        self.assertTrue(first.closed and second.closed)
        self.assertTrue(second.entered.is_set())
        self.assertEqual(self.client.reads, 0)

    def test_missing_game_keeps_cancelable_phase_fallback(self):
        self.client.phase = "InProgress"
        self.app._run_activation(self.client, self.activation)
        self.assertEqual(self.activation.cancelled.waits, [10, 10])
        self.assertEqual(self.client.reads, 2)
        self.assertEqual(self.client.accepts, [])

    def test_access_denied_is_visible_without_stopping_recovery(self):
        self.client.phase = "InProgress"
        self.find.side_effect = PermissionError("private details")
        with self.assertLogs(module.LOG, level="WARNING") as logs:
            self.app._run_activation(self.client, self.activation)
        self.assertEqual(len(logs.output), 1)
        self.assertNotIn("private details", str(logs.output))
        messages = list(self.app.messages.queue)
        self.assertTrue(any("Pausa no disponible" in message[1] for message in messages))
        self.assertEqual(self.activation.cancelled.waits, [10, 10])
        self.assertEqual(self.client.accepts, [])

    def test_game_launch_with_missing_client_still_enters_pause(self):
        self.client.connected = False
        self.client.connect = Mock(return_value=False)
        waiter = FakeWait(self.app.deactivate)
        self.find.side_effect = [None, waiter]
        self.app._run_activation(self.client, self.activation)
        self.assertEqual(self.client.connect.call_count, 1)
        self.assertEqual(self.client.reads, 0)
        self.assertTrue(waiter.closed)

    def test_cancel_signal_failure_does_not_prevent_exit(self):
        waiter = FakeWait()
        waiter.cancel = Mock(side_effect=OSError("sensitive message"))
        self.activation.game_wait = waiter
        with self.assertLogs(module.LOG, level="ERROR") as logs:
            self.app.close()
        self.assertTrue(self.activation.cancelled.is_set())
        self.assertTrue(self.app.stopping.is_set())
        self.assertFalse(self.app.is_active)
        self.assertNotIn("sensitive message", str(logs.output))

    def test_failed_native_wait_releases_handles_and_preserves_cancel(self):
        waiter = FakeWait(Mock(side_effect=OSError("failed")))
        self.find.return_value = waiter
        with self.assertLogs(module.LOG, level="WARNING"):
            self.assertFalse(self.app._pause_for_game(self.client, self.activation))
        self.assertTrue(waiter.closed)
        self.assertIsNone(self.activation.game_wait)
        self.app.deactivate()
        self.assertFalse(waiter.cancelled)


if __name__ == "__main__":
    unittest.main()
