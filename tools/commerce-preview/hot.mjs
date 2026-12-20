import http from "node:http";
// Only the opt-in sample app receives Next's hot-reload protocol.
export function hotReload(origin, target, cleanup) {
  const sockets = new Set();
  cleanup.push(() => {
    for (const socket of sockets) socket.destroy();
  });
  return (req, socket, head) => {
    const key = req.headers["sec-websocket-key"];
    if (
      req.method !== "GET" ||
      req.headers.host !== new URL(origin).host ||
      req.headers.origin !== origin ||
      !/^\/_next\/hmr(?:\?.*)?$/.test(req.url) ||
      !key ||
      sockets.size >= 6
    )
      return socket.destroy();
    sockets.add(socket);
    const q = http.request(target, {
      path: req.url,
      headers: {
        connection: "Upgrade",
        upgrade: "websocket",
        origin,
        host: req.headers.host,
        "sec-websocket-key": key,
        "sec-websocket-version": "13",
      },
    });
    q.on("error", () => socket.destroy()).on("response", () => socket.destroy());
    socket
      .on("error", () => socket.destroy())
      .once("close", () => {
        sockets.delete(socket);
        q.destroy();
      });
    q.once("upgrade", (reply, remote, first) => {
      socket.write(
        `HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: ${reply.headers["sec-websocket-accept"]}\r\n\r\n`,
      );
      remote.on("error", () => socket.destroy()).once("close", () => socket.destroy());
      socket.once("close", () => remote.destroy());
      if (head.length) remote.write(head);
      if (first.length) socket.write(first);
      socket.pipe(remote).pipe(socket);
    });
    q.end();
  };
}
