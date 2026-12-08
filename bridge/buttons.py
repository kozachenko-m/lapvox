"""Buttons on a wheel, button box or gamepad, for push to talk.

SDL (through pygame) reads every game controller Windows knows, with all of its buttons, and keeps reading
while the sim has the focus.
"""
import os
import threading
import time

os.environ.setdefault("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1")
os.environ.setdefault("SDL_VIDEODRIVER", "dummy")
os.environ.setdefault("PYGAME_HIDE_SUPPORT_PROMPT", "1")


def _sdl():
    import pygame
    pygame.display.init()                    # the event pump lives in the video subsystem
    pygame.joystick.init()
    return pygame


def _sticks(pygame) -> list:
    return [pygame.joystick.Joystick(i) for i in range(pygame.joystick.get_count())]


def capture(timeout=20.0) -> dict | None:
    """Wait for the next button press on any device: {"device", "guid", "button"}, or None on timeout."""
    pygame = _sdl()
    sticks = _sticks(pygame)
    held = None                              # buttons already down when we started do not count
    end = time.time() + timeout
    while time.time() < end:
        if any(e.type in (pygame.JOYDEVICEADDED, pygame.JOYDEVICEREMOVED) for e in pygame.event.get()):
            sticks = _sticks(pygame)
        down = {(js.get_guid(), b): js for js in sticks for b in range(js.get_numbuttons()) if js.get_button(b)}
        if held is None:
            held = set(down)
        for key, js in down.items():
            if key not in held:
                return {"device": js.get_name(), "guid": key[0], "button": key[1]}
        held &= set(down)
        time.sleep(0.02)
    return None


class PushToTalk:
    """Follows one button on one device. `open` is true while it is held and for a moment after."""
    TAIL = 0.4                               # seconds of microphone kept after the release

    def __init__(self, guid: str, device: str, button: int):
        self.guid, self.device, self.button = guid, device, int(button)
        self.held = False
        self.connected = False
        self._released = 0.0
        threading.Thread(target=self._run, name="push-to-talk", daemon=True).start()

    @property
    def open(self) -> bool:
        return self.held or time.time() - self._released < self.TAIL

    def _find(self, pygame):
        sticks = _sticks(pygame)
        for js in sticks:
            if js.get_guid() == self.guid:
                return js
        return next((js for js in sticks if js.get_name() == self.device), None)

    def _run(self):
        from .config import log
        pygame = _sdl()
        js, rescan = self._find(pygame), 0.0
        while True:
            changed = any(e.type in (pygame.JOYDEVICEADDED, pygame.JOYDEVICEREMOVED) for e in pygame.event.get())
            if changed or (js is None and time.time() > rescan):
                js, rescan = self._find(pygame), time.time() + 3.0
                if bool(js) != self.connected:
                    self.connected = bool(js)
                    log.info("push to talk: %s %s", self.device, "connected" if js else "not connected")
            down = False
            if js is not None:
                try:
                    down = self.button < js.get_numbuttons() and bool(js.get_button(self.button))
                except Exception:               # unplugged between two polls
                    js = None
            if self.held and not down:
                self._released = time.time()
            self.held = down
            time.sleep(0.02)
