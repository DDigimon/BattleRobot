#!/usr/bin/env python3
"""Serve the robot selection, play and wars frontend with the native backend."""

import argparse
import contextlib
import hashlib
import importlib.util
import json
import os
import signal
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, unquote, urlsplit


BASE = Path(__file__).resolve().parent
DEFAULT_DATA_ROOT = BASE / "data"
DEFAULT_RECORD_ROOT = BASE.parent / "records"
STATIC_ROOT = BASE / "static"
STATIC_ROUTES = {
    "/setting": ("setting.html", "text/html; charset=utf-8"),
    "/setting/": ("setting.html", "text/html; charset=utf-8"),
    "/play": ("play.html", "text/html; charset=utf-8"),
    "/play/": ("play.html", "text/html; charset=utf-8"),
    "/wars": ("wars.html", "text/html; charset=utf-8"),
    "/wars/": ("wars.html", "text/html; charset=utf-8"),
    "/static/style.css": ("style.css", "text/css; charset=utf-8"),
    "/static/app.js": ("app.js", "text/javascript; charset=utf-8"),
    "/static/assembly.js": ("assembly.js", "text/javascript; charset=utf-8"),
    "/static/assembly.css": ("assembly.css", "text/css; charset=utf-8"),
    "/static/assembly_viewer.js": ("assembly_viewer.js", "text/javascript; charset=utf-8"),
    "/static/assembly_layout.js": ("assembly_layout.js", "text/javascript; charset=utf-8"),
    "/static/global_refresh.js": ("global_refresh.js", "text/javascript; charset=utf-8"),
    "/static/activity.js": ("activity.js", "text/javascript; charset=utf-8"),
    "/static/factory_reset.js": ("factory_reset.js", "text/javascript; charset=utf-8"),
    "/static/i18n.js": ("i18n.js", "text/javascript; charset=utf-8"),
    "/static/locales/ui.en.js": ("locales/ui.en.js", "text/javascript; charset=utf-8"),
    "/static/locales/game.en.js": ("locales/game.en.js", "text/javascript; charset=utf-8"),
    "/static/locales/workshop.en.js": ("locales/workshop.en.js", "text/javascript; charset=utf-8"),
    "/static/vendor/assembly-three.js": ("vendor/assembly-three.js", "text/javascript; charset=utf-8"),
}
BACKEND_GET_ROUTES = frozenset(
    {"/api/status", "/api/robots", "/api/tuning", "/api/debug-scene", "/api/battery", "/api/round", "/api/wars"}
)


def load_backend():
    """Load only the independent robot backend beside this entry point."""
    source = BASE / "robot_backend.py"
    if not source.is_file():
        raise FileNotFoundError(f"Robot backend not found: {source}")
    spec = importlib.util.spec_from_file_location(
        "robot_display_roster_backend", source
    )
    if spec is None or spec.loader is None:
        raise ImportError(f"Cannot load robot backend: {source}")
    backend = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(backend)
    handler = getattr(backend, "Handler", None)
    if not isinstance(handler, type) or not issubclass(handler, BaseHTTPRequestHandler):
        raise ImportError(f"Robot backend has no compatible Handler: {source}")
    return backend


def _frontend_bundle(frontend_root, assembly_catalogue):
    """Keep HTML and static responses on one immutable bundle per HTTP process."""
    frontend = {}
    for path in sorted(frontend_root.rglob("*")):
        if path.is_file():
            if path.is_symlink() or not path.resolve().is_relative_to(frontend_root):
                raise OSError("Invalid static bundle path")
            frontend[path.relative_to(frontend_root).as_posix()] = path.read_bytes()
    version = hashlib.sha256()
    contracts = {"contract/" + path.name: path.read_bytes()
                 for path in sorted(BASE.iterdir()) if path.is_file() and path.suffix in {".py", ".json"}}
    contracts["contract/PARTS_MANUAL.md"] = (BASE/"PARTS_MANUAL.md").read_bytes()
    contracts["contract/PARTS_MANUAL.en.md"] = (BASE/"PARTS_MANUAL.en.md").read_bytes()
    if assembly_catalogue is not None:
        contracts["contract/assembly_catalogue.json"] = Path(assembly_catalogue).read_bytes()
    for name, body in sorted({**{"static/" + name: body for name, body in frontend.items()}, **contracts}.items()):
        version.update(name.encode() + b"\0" + hashlib.sha256(body).digest())
    return frontend, version.hexdigest()


def create_handler(data_root=DEFAULT_DATA_ROOT, static_root=STATIC_ROOT, *,
                   assembly_catalogue=None, assembly_elements_root=None, record_root=None, reset_controller=None):
    """Bind all data to display/; no browser_view state is read or written."""
    backend = load_backend()
    frontend, client_version = _frontend_bundle(Path(static_root).resolve(), assembly_catalogue)
    parts_manual = {locale:(BASE/name).read_bytes() for locale,name in
                    (("zh", "PARTS_MANUAL.md"), ("en", "PARTS_MANUAL.en.md"))}
    meta = ('<meta name="dg-client-version" content="' + client_version + '">\n').encode()

    bound_data_root = Path(data_root).resolve()
    backend.DATA_ROOT = bound_data_root
    assembly_spec = importlib.util.spec_from_file_location("robot_assembly_policy", BASE / "assembly.py")
    assembly = importlib.util.module_from_spec(assembly_spec)
    assembly_spec.loader.exec_module(assembly)
    store_options = {}
    if assembly_catalogue is not None:
        store_options["catalogue_path"] = assembly_catalogue
    if assembly_elements_root is not None:
        store_options["elements_root"] = assembly_elements_root
    assembly_store = assembly.AssemblyStore(bound_data_root, **store_options)
    publication_store = backend.publications.PublicationStore(assembly_store)
    activity_spec = importlib.util.spec_from_file_location("robot_activity", BASE / "activity.py")
    activity = importlib.util.module_from_spec(activity_spec)
    activity_spec.loader.exec_module(activity)
    recorder = activity.ActivityStore(record_root)
    reset = reset_controller
    factory_spec = importlib.util.spec_from_file_location("robot_factory_reset", BASE / "factory_reset.py")
    factory = importlib.util.module_from_spec(factory_spec)
    factory_spec.loader.exec_module(factory)
    if reset is True:
        reset = factory.FactoryResetController(bound_data_root, BASE/"roster_runtime", control_lock=backend.CONTROL_LOCK)
    elif reset is not None:
        reset.control_lock = backend.CONTROL_LOCK
    request_context = threading.local()
    def reset_error(error):
        rejected = backend.ControlActiveError(str(error))
        rejected.code = getattr(error, "code", "reset_conflict")
        return rejected
    def read_gate():
        if reset is not None:
            try:
                reset.assert_available(getattr(request_context, "generation", None))
            except ValueError as error:
                raise reset_error(error) from error
    backend.BUSINESS_GATE = read_gate if reset is not None else None
    def record_trajectory(category, payload):
        return recorder.record(category, payload)
    if reset is not None:
        reset.on_stage = lambda payload:recorder.record("operations", payload)
        def quiesce():
            now = time.time()
            if backend.owner(bound_data_root).get("stopped") is False:
                backend.close_owner(bound_data_root, now)
            if (bound_data_root/"roster_wars.json").exists():
                intent = backend.wars.config(bound_data_root, backend._wars_backend())
                lease = backend.wars.connection(bound_data_root, intent)
                if lease["connected"]:
                    backend.wars.update(bound_data_root, dict(action="pause", robot_id=intent["blue_robot_id"],
                        selection_revision=intent["selection_revision"], round_revision=intent["round_revision"],
                        round_id=intent["round_id"], sent_at=now, match_id=intent["match_id"],
                        session_id=lease["session_id"], seq=lease["seq"]+1,
                        expected_connection_revision=lease["revision"]), backend._wars_backend(), now)
        reset.quiesce = quiesce
    recorder.start()
    trajectory = None
    if record_root is not None:
        try:
            trajectory_spec = importlib.util.spec_from_file_location("robot_activity_trajectory", BASE / "activity_trajectory.py")
            trajectory_module = importlib.util.module_from_spec(trajectory_spec)
            trajectory_spec.loader.exec_module(trajectory_module)
            trajectory = trajectory_module.TrajectoryRecorder(bound_data_root, record_trajectory)
            trajectory.start()
        except Exception as error:
            recorder.note_error(error)

    class DisplayHandler(backend.Handler):
        data_root = bound_data_root

        @classmethod
        def close_recording(cls):
            try:
                if reset is not None:
                    reset.close(timeout=3)
                if trajectory is not None:
                    trajectory.stop(timeout=3)
            finally:
                recorder.close(timeout=3)

        def on_request_parsed(self, change):
            self._activity_request = (urlsplit(self.path).path, change)

        def json_response(self, code, value):
            request = getattr(self, "_activity_request", None)
            self._activity_request = None
            if request is not None:
                try:
                    recorder.record_request(request[0], request[1], code, getattr(self, "_request_epochs", None))
                except Exception as error:
                    recorder.note_error(error)
            locale = backend.ui_locale.language(parse_qs(urlsplit(self.path).query, keep_blank_values=True), getattr(self, "headers", {}).get("X-DG-Language"))
            return super().json_response(code, backend.ui_locale.present_response(value, urlsplit(self.path).path, locale))

        @contextlib.contextmanager
        def mutation_scope(self):
            if reset is None:
                yield
                return
            with contextlib.ExitStack() as stack:
                try:
                    stack.enter_context(reset.mutation_scope(self.headers.get("X-DG-Reset-Generation")))
                except ValueError as error:
                    raise reset_error(error) from error
                self._request_epochs = reset.epochs()
                yield

        def call_read(self, function, *args):
            if reset is None:
                return function(*args)
            read_gate()
            with backend.CONTROL_LOCK:
                read_gate()
                return function(*args)

        def do_GET(self):
            request_context.generation = reset.generation if reset is not None else None
            try:
                return self._do_GET()
            finally:
                request_context.generation = None

        def _do_GET(self):
            route = unquote(urlsplit(self.path).path)
            locale = backend.ui_locale.language(parse_qs(urlsplit(self.path).query, keep_blank_values=True), getattr(self, "headers", {}).get("X-DG-Language"))
            if route == "/api/reset":
                try:
                    query = parse_qs(urlsplit(self.path).query, keep_blank_values=True)
                    if set(query)-{"request_id", "lang"} or any(len(v) != 1 for v in query.values()):
                        raise ValueError("Invalid reset status query")
                    value = (reset.status(query.get("request_id", [None])[0]) if reset is not None else
                             dict(enabled=False, generation=0, data_generation=0, phase="idle", stage="idle", available=True))
                    return self.json_response(200, value)
                except FileNotFoundError as error:
                    return self.json_response(404, {"error": str(error)})
                except ValueError as error:
                    return self.json_response(400, {"error": str(error)})
            if route == "/api/activity/status":
                return self.json_response(200, dict(recorder.status(), trajectory=trajectory.status() if trajectory is not None else None))
            if route == "/api/activity/records":
                try:
                    return self.json_response(200, recorder.records(parse_qs(urlsplit(self.path).query, keep_blank_values=True)))
                except (ValueError, TypeError) as error:
                    return self.json_response(400, {"error": str(error)})
                except OSError as error:
                    recorder.note_error(error)
                    return self.json_response(503, {"error": "Activity records unavailable"})
            if route == "/api/client-version":
                return self.json_response(200, {"version": client_version})
            if route == "/api/parts/manual":
                try:
                    return self.json_response(200, backend.part_presentation.manual_document(assembly_store.catalogue(), locale=locale))
                except (OSError, ValueError, TypeError) as error:
                    return self.json_response(503, {"error": backend.part_presentation.present_error(str(error))})
            if route == "/parts-manual":
                return self.respond(200, parts_manual[locale], "text/markdown; charset=utf-8")
            if route.startswith(("/api/assembly/", "/assembly-assets/")):
                try:
                    if route == "/api/assembly/catalogue":
                        return self.json_response(200, backend.part_presentation.present_catalogue(assembly_store.catalogue(), locale=locale))
                    if route == "/api/assembly/designs":
                        return self.json_response(200, self.call_read(assembly_store.list))
                    if route == "/api/assembly/publications":
                        query = parse_qs(urlsplit(self.path).query)
                        return self.json_response(200, self.call_read(publication_store.status,
                            query.get("design_id", [""])[0],
                            int(query.get("design_revision", ["0"])[0])))
                    if route.startswith("/api/assembly/robots/") and route.endswith("/thumbnail"):
                        identity = route.removeprefix("/api/assembly/robots/").removesuffix("/thumbnail")
                        return self.respond(200, self.call_read(publication_store.thumbnail, identity), "image/png")
                    if route.startswith("/api/assembly/designs/"):
                        return self.json_response(200, self.call_read(assembly_store.get, route.removeprefix("/api/assembly/designs/")))
                    if route.startswith("/assembly-assets/"):
                        path = assembly_store.asset(route.removeprefix("/assembly-assets/"))
                        return self.respond(200, path.read_bytes(), "model/gltf-binary")
                except backend.ControlActiveError as error:
                    return self.json_response(503, {"error": str(error), "code": error.code})
                except (assembly.MissingError, backend.publications.MissingError) as error:
                    return self.json_response(404, {"error": str(error)})
                except (ValueError, TypeError, OSError) as error:
                    return self.json_response(400, {"error": str(error)})
                return self.respond(404, b"Not found", "text/plain")
            if route == "/":
                return self.respond(
                    302,
                    b"",
                    "text/plain; charset=utf-8",
                    headers={"Location": "/setting"},
                )
            if route in STATIC_ROUTES:
                name, kind = STATIC_ROUTES[route]
                body = frontend.get(name)
                if body is None:
                    return self.respond(404, b"Static file not available", "text/plain")
                if kind.startswith("text/html"):
                    marker = b"<head>"
                    if body.count(marker) != 1 or b'name="dg-client-version"' in body:
                        return self.respond(500, b"Invalid frontend version template", "text/plain")
                    body = body.replace(marker, marker + meta, 1)
                return self.respond(200, body, kind)
            if route in BACKEND_GET_ROUTES or route.startswith(("/frame/", "/stream/")):
                try:
                    read_gate()
                    if route == "/api/robots":
                        return self.json_response(200, self.call_read(backend.roster_snapshot, bound_data_root, locale))
                except backend.ControlActiveError as error:
                    return self.json_response(503, {"error": str(error), "code": error.code})
                return super().do_GET()
            thumbnails = {
                robot["thumbnail"]: robot["id"]
                for robot in backend.catalogue()["robots"]
            }
            if route in thumbnails:
                body = frontend.get("robots/" + thumbnails[route] + ".png")
                if body is None:
                    return self.respond(404, b"Preview unavailable", "text/plain")
                return self.respond(200, body, "image/png")
            return self.respond(404, b"Not found", "text/plain")

        def do_POST(self):
            # Assembly recipes have their own bounded body policy. The native
            # motion backend keeps its existing 4096-byte command limit.
            route = urlsplit(self.path).path
            self._request_epochs = reset.epochs() if reset is not None else None
            self._activity_request = (route, None)
            if route == "/api/reset":
                if self.headers.get("Origin") and urlsplit(self.headers["Origin"]).netloc != self.headers.get("Host"):
                    return self.json_response(403, {"error": "Origin rejected"})
                try:
                    if reset is None:
                        raise factory.ResetError("Factory reset is not enabled")
                    size = int(self.headers.get("Content-Length", "0"))
                    if self.headers.get("Transfer-Encoding") or not 0 < size <= 4096:
                        raise factory.ResetError("Invalid reset request size")
                    change = json.loads(self.rfile.read(size))
                    self.on_request_parsed(change)
                    return self.json_response(202, reset.request(change))
                except ValueError as error:
                    if not hasattr(error, "code"):
                        return self.json_response(400, {"error": str(error)})
                    return self.json_response(409, {"error": str(error), "code": error.code})
                except TypeError as error:
                    return self.json_response(400, {"error": str(error)})
            if route == "/api/activity/events":
                if self.headers.get("Origin") and urlsplit(self.headers["Origin"]).netloc != self.headers.get("Host"):
                    return self.json_response(403, {"error": "Origin rejected"})
                try:
                    if self.headers.get("Transfer-Encoding"):
                        raise ValueError("Activity requests require Content-Length")
                    size = int(self.headers.get("Content-Length", "0"))
                    if not 0 < size <= activity.MAX_BODY_BYTES:
                        raise ValueError("Activity request is outside its bounded body limit")
                    change = json.loads(self.rfile.read(size))
                    return self.json_response(202, recorder.enqueue_batch(change))
                except (ValueError, TypeError, RecursionError) as error:
                    self.close_connection = True
                    return self.json_response(400, {"error": str(error)})
            if route not in {"/api/assembly/designs", "/api/assembly/publish", "/api/assembly/robots/visibility"}:
                return super().do_POST()
            if self.headers.get("Origin") and urlsplit(self.headers["Origin"]).netloc != self.headers.get("Host"):
                self.close_connection = True
                return self.json_response(403, {"error": "Origin rejected"})
            try:
                if self.headers.get("Transfer-Encoding"):
                    raise ValueError("Assembly requests require Content-Length")
                size = int(self.headers.get("Content-Length", "0"))
                limit = (4096 if route == "/api/assembly/robots/visibility" else
                         backend.publications.MAX_BODY_BYTES if route == "/api/assembly/publish" else assembly.MAX_BODY_BYTES)
                if not 0 < size <= limit:
                    raise ValueError("Assembly request is outside its bounded body limit")
                change = json.loads(self.rfile.read(size))
                self.on_request_parsed(change)
                with self.mutation_scope():
                    if route == "/api/assembly/robots/visibility":
                        value = backend.update_robot_visibility(bound_data_root, change, publication_store)
                    elif route == "/api/assembly/publish":
                        with backend.CONTROL_LOCK:
                            backend.require_debug_editable(bound_data_root, time.time())
                            value = publication_store.publish(change)
                    else:
                        value = assembly_store.save(change)
                return self.json_response(200, value)
            except backend.ControlActiveError as error:
                return self.json_response(409, {"error": str(error), "code": getattr(error, "code", "control_active" if route == "/api/assembly/robots/visibility" else "design_conflict")})
            except backend.publications.MissingError as error:
                return self.json_response(404 if route == "/api/assembly/robots/visibility" else 400, {"error": str(error)})
            except (assembly.ConflictError, backend.publications.ConflictError) as error:
                return self.json_response(409, {"error": str(error), "code": "design_conflict"})
            except (ValueError, TypeError, OSError, RecursionError) as error:
                self.close_connection = True
                return self.json_response(400, {"error": backend.part_presentation.present_error(str(error))})

    return DisplayHandler


class DisplayHTTPServer(ThreadingHTTPServer):
    def server_close(self):
        try:
            self.RequestHandlerClass.close_recording()
        finally:
            super().server_close()


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, default=8766)
    parser.add_argument(
        "--record-root",
        type=Path,
        default=os.environ.get("DG_ROBOT_WAR_RECORD_ROOT") or DEFAULT_RECORD_ROOT,
        help="Path to the activity and trajectory output directory (or set DG_ROBOT_WAR_RECORD_ROOT; default: <project>/records)",
    )
    parser.add_argument("--no-recording", action="store_true")
    parser.add_argument(
        "--data-root",
        type=Path,
        default=DEFAULT_DATA_ROOT,
        help="Unity runtime data directory (default: <project>/display/data)",
    )
    parser.add_argument(
        "--assembly-elements-root",
        type=Path,
        help="Directory containing the parts and bundles GLB files (default: <project>/data/elements)",
    )
    args = parser.parse_args(argv)
    if not 1 <= args.port <= 65535:
        parser.error("--port must be between 1 and 65535")
    data_root = args.data_root.expanduser().resolve()
    elements_root = args.assembly_elements_root.expanduser() if args.assembly_elements_root else None
    handler = None
    try:
        handler = create_handler(
            data_root,
            assembly_elements_root=elements_root,
            record_root=None if args.no_recording else args.record_root.expanduser(),
            reset_controller=True if data_root == DEFAULT_DATA_ROOT.resolve() else None,
        )
        server = DisplayHTTPServer(("127.0.0.1", args.port), handler)
    except (OSError, ImportError, ValueError) as error:
        if handler is not None:
            handler.close_recording()
        parser.exit(1, f"Cannot start display: {error}\n")
    print(
        f"Display: http://127.0.0.1:{args.port}/setting "
        "(use private tunnel forwarding)",
        flush=True,
    )
    previous_sigterm = None
    if threading.current_thread() is threading.main_thread():
        previous_sigterm = signal.getsignal(signal.SIGTERM)
        def stop_http(_signum, _frame):
            raise KeyboardInterrupt
        signal.signal(signal.SIGTERM, stop_http)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        try:
            server.server_close()
        finally:
            if previous_sigterm is not None:
                signal.signal(signal.SIGTERM, previous_sigterm)


if __name__ == "__main__":
    main()
