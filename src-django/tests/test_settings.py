"""Settings defaults that keep a deployment closed unless it opts in."""

from __future__ import annotations

import importlib
import os
from types import ModuleType
from unittest import mock

from django.core.exceptions import ImproperlyConfigured
from django.test import SimpleTestCase

import config.settings as settings_module

BASE_ENV = {
    "DATABASE_URL": "sqlite://:memory:",
    "BUDGET_ALLOWED_HOSTS": "budget.example.com",
}


def load_settings(**overrides: str) -> ModuleType:
    """Reload ``config.settings`` against a fully controlled environment.

    ``load_dotenv`` is disabled so the repository ``.env`` cannot supply values
    the test meant to leave unset.
    """
    with (
        mock.patch.dict(os.environ, {**BASE_ENV, **overrides}, clear=True),
        mock.patch("dotenv.load_dotenv"),
    ):
        return importlib.reload(settings_module)


class SettingsDefaultTests(SimpleTestCase):
    def setUp(self) -> None:
        self.addCleanup(self._restore_settings_module)

    @staticmethod
    def _restore_settings_module() -> None:
        # The reload only rebinds module attributes; Django's own settings object
        # copied its values at startup and is unaffected by these tests.
        with (
            mock.patch.dict(os.environ, {**BASE_ENV, "BUDGET_DEBUG": "true"}, clear=True),
            mock.patch("dotenv.load_dotenv"),
        ):
            importlib.reload(settings_module)

    def test_debug_defaults_to_off(self) -> None:
        module = load_settings(BUDGET_SECRET_KEY="s" * 64)
        self.assertFalse(module.DEBUG)
        self.assertFalse(module.TEST_MODE)

    def test_release_label_does_not_enable_debug(self) -> None:
        for label in ("staging", "prod", "Production", "production"):
            with self.subTest(label=label):
                module = load_settings(BUDGET_ENV=label, BUDGET_SECRET_KEY="s" * 64)
                self.assertFalse(module.DEBUG)

    def test_test_mode_requires_explicit_opt_in(self) -> None:
        module = load_settings(BUDGET_DEBUG="true")
        self.assertTrue(module.DEBUG)
        self.assertFalse(module.TEST_MODE)

    def test_test_mode_is_impossible_without_debug(self) -> None:
        module = load_settings(BUDGET_TEST_MODE="true", BUDGET_SECRET_KEY="s" * 64)
        self.assertFalse(module.DEBUG)
        self.assertFalse(module.TEST_MODE)

    def test_secret_key_required_when_debug_is_off(self) -> None:
        with self.assertRaises(ImproperlyConfigured):
            load_settings()

    def test_development_placeholder_rejected_outside_debug(self) -> None:
        with self.assertRaises(ImproperlyConfigured):
            load_settings(BUDGET_SECRET_KEY="django-insecure-dev-only-budget-ai")

    def test_debug_mode_falls_back_to_development_key(self) -> None:
        module = load_settings(BUDGET_DEBUG="true")
        self.assertEqual("django-insecure-dev-only-budget-ai", module.SECRET_KEY)
        self.assertFalse(module.SESSION_COOKIE_SECURE)

    def test_production_config_is_secure(self) -> None:
        module = load_settings(BUDGET_SECRET_KEY="s" * 64)
        self.assertFalse(module.DEBUG)
        self.assertTrue(module.SESSION_COOKIE_SECURE)
        self.assertTrue(module.CSRF_COOKIE_SECURE)
        self.assertEqual(["budget.example.com"], module.ALLOWED_HOSTS)
