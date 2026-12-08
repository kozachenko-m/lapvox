"""Entry point of the packaged coach (coach.exe in the engine folder of the app). Same as `python -m bridge`."""
from bridge.__main__ import main

if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        pass
