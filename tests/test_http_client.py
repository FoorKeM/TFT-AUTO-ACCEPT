"""Cliente HTTPS con conexiones simuladas: ninguna petición real."""

import http.client
import ssl
import unittest
from unittest.mock import Mock, patch

import http_client
from http_client import MAX_BODY, HttpConnectionError, HttpError, HttpsSession, HttpTimeout


def reply(status=200, body=b"{}", will_close=False):
    response = Mock(status=status, will_close=will_close)
    response.read.return_value = body
    return response


class HttpsSessionTests(unittest.TestCase):
    def setUp(self):
        self.connection = Mock(sock=None)
        self.connection.connect.side_effect = lambda: setattr(self.connection, "sock", Mock())
        self.connection.close.side_effect = lambda: setattr(self.connection, "sock", None)
        self.connection.getresponse.return_value = reply()
        patcher = patch.object(http.client, "HTTPSConnection", return_value=self.connection)
        self.factory = patcher.start()
        self.addCleanup(patcher.stop)
        dropped = patch.object(http_client, "_dropped", return_value=False)
        dropped.start()
        self.addCleanup(dropped.stop)

    def test_remote_session_verifies_certificate_and_hostname(self):
        session = HttpsSession(verify=True)
        self.assertEqual(session.context.verify_mode, ssl.CERT_REQUIRED)
        self.assertTrue(session.context.check_hostname)

    def test_local_session_skips_only_certificate_checks(self):
        session = HttpsSession(verify=False)
        self.assertEqual(session.context.verify_mode, ssl.CERT_NONE)
        self.assertFalse(session.context.check_hostname)

    def test_request_sends_json_auth_and_uses_both_timeouts(self):
        session = HttpsSession(verify=True, timeout=(1.0, 2.0))
        session.auth = ("riot", "UNIT_SECRET")
        response = session.request("POST", "https://example.invalid:2999/path?x=1",
                                    headers={"X-Test": "1"}, json={"a": 1})
        self.factory.assert_called_once_with("example.invalid", 2999, timeout=1.0, context=session.context)
        self.connection.sock.settimeout.assert_called_with(2.0)
        method, path = self.connection.request.call_args.args
        kwargs = self.connection.request.call_args.kwargs
        self.assertEqual((method, path), ("POST", "/path?x=1"))
        self.assertEqual(kwargs["body"], b'{"a": 1}')
        self.assertEqual(kwargs["headers"]["Content-Type"], "application/json")
        self.assertEqual(kwargs["headers"]["X-Test"], "1")
        self.assertTrue(kwargs["headers"]["Authorization"].startswith("Basic "))
        self.assertEqual((response.status_code, response.json()), (200, {}))

    def test_connection_is_reused_for_the_same_host(self):
        session = HttpsSession()
        session.request("GET", "https://example.invalid/a")
        session.request("GET", "https://example.invalid/b")
        self.factory.assert_called_once()
        self.connection.connect.assert_called_once()

    def test_redirects_are_returned_not_followed(self):
        self.connection.getresponse.return_value = reply(302, b"")
        self.assertEqual(HttpsSession().request("GET", "https://example.invalid/").status_code, 302)
        self.connection.request.assert_called_once()

    def test_errors_are_classified_and_discard_the_connection(self):
        for error, expected in ((TimeoutError("secret"), HttpTimeout),
                                (ConnectionResetError("secret"), HttpConnectionError),
                                (ssl.SSLError("secret"), HttpConnectionError),
                                (http.client.RemoteDisconnected("secret"), HttpConnectionError)):
            with self.subTest(error=type(error).__name__):
                session = HttpsSession()
                self.connection.request.side_effect = error
                with self.assertRaises(expected) as caught:
                    session.request("GET", "https://example.invalid/")
                self.assertNotIn("secret", str(caught.exception))
                self.assertEqual(session.connections, {})
        self.connection.request.side_effect = None

    def test_oversized_or_closing_responses_drop_the_connection(self):
        session = HttpsSession()
        self.connection.getresponse.return_value = reply(body=b"x" * (MAX_BODY + 1))
        with self.assertRaises(HttpError):
            session.request("GET", "https://example.invalid/")
        self.assertEqual(session.connections, {})
        self.connection.getresponse.return_value = reply(will_close=True)
        self.assertEqual(session.request("GET", "https://example.invalid/").status_code, 200)
        self.assertEqual(session.connections, {})

    def test_only_https_urls_are_accepted(self):
        for url in ("http://example.invalid/", "https:///path", "file:///c:/x"):
            with self.subTest(url=url), self.assertRaises(HttpError):
                HttpsSession().request("GET", url)
        self.factory.assert_not_called()

    def test_close_releases_every_connection(self):
        session = HttpsSession()
        session.request("GET", "https://example.invalid/")
        session.close()
        self.assertEqual(session.connections, {})
        self.connection.close.assert_called()


if __name__ == "__main__":
    unittest.main()
