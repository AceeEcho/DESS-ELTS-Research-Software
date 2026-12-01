"use strict";

const byId = (id) => document.getElementById(id);
const transport = byId("transport");
const usbPort = byId("usb-port");
const tcpHost = byId("tcp-host");
const tcpPort = byId("tcp-port");
const isolated = byId("isolated");
const trace = byId("trace");
const commandInput = byId("command");
const commands = new Set(["hello", "start", "heartbeat", "stop"]);
let current = { phase: "ready", endpoint: null, events: [] };
let traceKey = "";
let submitting = false;
let polling = false;
let requestVersion = 0;

async function request(path, body) {
  const options = body === undefined ? {} : {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body)
  };
  const response = await fetch(path, options);
  const data = await response.json();
  if (!response.ok) throw new Error(data.error || "The dashboard request failed.");
  return data;
}

function showError(message = "") {
  byId("error").textContent = message;
  byId("error").hidden = !message;
}

function updateControls() {
  const usb = transport.value === "usb";
  const connected = Boolean(current.endpoint);
  const endpointReady = usb ? Boolean(usbPort.value) : tcpHost.value.trim() && tcpPort.validity.valid && tcpPort.value;
  byId("usb-fields").hidden = !usb;
  byId("tcp-fields").hidden = usb;
  byId("connection-fields").disabled = connected || submitting;
  byId("connect").disabled = connected || submitting || !endpointReady;
  byId("disconnect").disabled = !connected || submitting;
  commandInput.disabled = !connected;
  commandInput.readOnly = submitting;
  byId("download").disabled = current.events.length === 0;
}

async function refreshPorts() {
  const previous = usbPort.value;
  try {
    const { ports } = await request("/api/ports");
    const choices = ports.map((port) => new Option(port, port));
    usbPort.replaceChildren(...(choices.length ? choices : [new Option("No matching port", "")]));
    if (ports.includes(previous)) usbPort.value = previous;
    byId("port-note").textContent = ports.length
      ? "Detected Jetson USB device (0955:7020)."
      : "Connect a Jetson that exposes a USB serial port, then refresh.";
  } catch (error) {
    byId("port-note").textContent = "The port list could not be read.";
    showError(error.message);
  }
  updateControls();
}

function element(tag, text, className) {
  const node = document.createElement(tag);
  node.textContent = text;
  if (className) node.className = className;
  return node;
}

function traceRow(event) {
  const row = document.createElement("li");
  const meta = document.createElement("div");
  meta.className = "trace-meta";
  const timestamp = element("time", event.time.slice(11, 23) + " UTC");
  timestamp.dateTime = event.time;
  const tone = event.label === "Verified ACK" ? "verified" : event.label === "Rejected" ? "rejected" : "";
  meta.append(element("span", event.direction, "direction"), element("strong", event.label, tone), timestamp);
  if (event.elapsedMs !== null) meta.append(element("span", event.elapsedMs.toFixed(1) + " ms", "elapsed"));
  const body = typeof event.frame === "string" ? event.frame : JSON.stringify(event.frame);
  row.append(meta, element("pre", body));
  return row;
}

function render(status) {
  if (current.endpoint && !status.endpoint) isolated.checked = false;
  current = status;
  const endpoint = status.endpoint;
  if (endpoint) {
    transport.value = endpoint.transport;
    if (endpoint.transport === "tcp") {
      tcpHost.value = endpoint.host;
      tcpPort.value = endpoint.port;
    } else {
      if (!Array.from(usbPort.options).some((option) => option.value === endpoint.port)) {
        usbPort.add(new Option(endpoint.port, endpoint.port));
      }
      usbPort.value = endpoint.port;
    }
  }
  const phase = byId("phase");
  if (phase.dataset.phase !== status.phase) {
    phase.dataset.phase = status.phase;
    phase.textContent = { ready: "Ready", passed: "Verified", failed: "Failed" }[status.phase];
  }
  if (byId("message").textContent !== status.message) byId("message").textContent = status.message;
  byId("sent").textContent = status.events.filter((event) => event.direction === "TX").length;
  byId("acked").textContent = status.events.filter((event) => event.label === "Verified ACK").length;
  byId("empty").hidden = status.events.length > 0;
  const nextTrace = JSON.stringify(status.events);
  if (nextTrace !== traceKey) {
    trace.replaceChildren(...status.events.map(traceRow));
    traceKey = nextTrace;
  }
  updateControls();
}

async function submit(path, body) {
  requestVersion++;
  submitting = true;
  showError();
  updateControls();
  try {
    render(await request(path, body));
  } catch (error) {
    showError(error.message);
  } finally {
    submitting = false;
    updateControls();
  }
}

async function connect() {
  const body = { transport: transport.value };
  if (body.transport === "usb") {
    body.port = usbPort.value;
  } else {
    body.host = tcpHost.value.trim();
    body.port = Number(tcpPort.value);
  }
  await submit("/api/connect", body);
  if (!commandInput.disabled) commandInput.focus();
}

async function send() {
  if (submitting || commandInput.disabled) return;
  const command = commandInput.value.trim().toLowerCase();
  if (!commands.has(command)) {
    showError("Type start, heartbeat, stop, or hello.");
    return;
  }
  await submit("/api/command", { command: command.toUpperCase(), condition: byId("condition").value,
    outputsIsolated: isolated.checked });
  commandInput.select();
}

async function poll() {
  if (polling || submitting) return;
  polling = true;
  const version = requestVersion;
  try {
    const status = await request("/api/status");
    if (!submitting && version === requestVersion) render(status);
  } catch (error) {
    showError("Dashboard disconnected. Keep the launcher window open and reload.");
  } finally {
    polling = false;
  }
}

byId("setup").addEventListener("submit", (event) => event.preventDefault());
for (const field of [transport, usbPort, tcpHost, tcpPort, isolated]) field.addEventListener("input", updateControls);
byId("refresh").addEventListener("click", refreshPorts);
byId("connect").addEventListener("click", connect);
byId("disconnect").addEventListener("click", () => submit("/api/disconnect", {}));
commandInput.addEventListener("keydown", (event) => {
  if (event.key === "Enter" && !event.repeat && !event.isComposing) {
    event.preventDefault();
    send();
  }
});
byId("download").addEventListener("click", () => {
  const url = URL.createObjectURL(new Blob([JSON.stringify(current, null, 2) + "\n"], { type: "application/json" }));
  const link = document.createElement("a");
  link.href = url;
  link.download = "elts-tracker-bench.json";
  link.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
});
updateControls();
refreshPorts();
poll();
setInterval(poll, 250);
