// WebSocket del navegador como cuatro primitivas. No interpreta mensajes: el protocolo, los límites y las decisiones están en C#.
const MAX_QUEUED = 64;

export function open(url) {
  return new Promise((resolve, reject) => {
    const socket = new WebSocket(url);
    const connection = { socket, queue: [], waiting: null, closed: false };
    const finish = () => {
      connection.closed = true;
      connection.waiting?.("");
      connection.waiting = null;
      reject(new Error("WebSocket closed")); // sin efecto si ya se abrió
    };
    socket.onopen = () => resolve(connection);
    socket.onclose = finish;
    socket.onerror = finish;
    socket.onmessage = ({ data }) => {
      if (typeof data !== "string" || connection.queue.length >= MAX_QUEUED) { socket.close(); finish(); return; }
      if (connection.waiting) { connection.waiting(data); connection.waiting = null; }
      else connection.queue.push(data);
    };
  });
}

export function send(connection, text) {
  if (connection.closed || connection.socket.readyState !== WebSocket.OPEN) return false;
  connection.socket.send(text);
  return true;
}

// Resuelve con el siguiente mensaje, o con "" cuando la conexión ha terminado.
export function receive(connection) {
  if (connection.queue.length > 0) return Promise.resolve(connection.queue.shift());
  if (connection.closed) return Promise.resolve("");
  return new Promise((resolve) => { connection.waiting = resolve; });
}

export function close(connection) {
  connection.socket.close();
}
