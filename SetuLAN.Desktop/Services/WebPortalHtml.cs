namespace SetuLAN.Desktop.Services;

/// <summary>
/// Self-contained, lightweight offline HTML/CSS/JS web portal served at `/`.
/// Zero external CDN resources — fully compliant with strict CSP and offline LAN/Ethernet use.
/// </summary>
public static class WebPortalHtml
{
    public const string StrictCsp =
        "default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

    public static string Render() => """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>SetuLAN — Local Transfer Portal</title>
<style>
  :root {
    --bg: #f3f5f8;
    --surface: #ffffff;
    --surface-alt: #f8fafc;
    --border: #d9e0ea;
    --text: #111827;
    --muted: #5b6678;
    --accent: #0f6cbd;
    --accent-hover: #115ea3;
    --danger: #b42318;
    --danger-bg: #fef3f2;
    --ok: #067647;
    --ok-bg: #ecfdf3;
    --radius: 10px;
  }
  @media (prefers-color-scheme: dark) {
    :root {
      --bg: #17191d;
      --surface: #21242b;
      --surface-alt: #282c35;
      --border: #343a46;
      --text: #f3f4f6;
      --muted: #9ca3af;
      --accent: #4f9cf9;
      --accent-hover: #6cb0ff;
      --danger: #f97066;
      --danger-bg: #3b1d1b;
      --ok: #47cd89;
      --ok-bg: #163024;
    }
  }
  * { box-sizing: border-box; }
  body {
    margin: 0;
    font-family: "Segoe UI Variable", "Segoe UI", system-ui, -apple-system, sans-serif;
    background: var(--bg);
    color: var(--text);
    line-height: 1.45;
  }
  .wrap { max-width: 780px; margin: 0 auto; padding: 20px 16px 40px; }
  header {
    display: flex; align-items: center; justify-content: space-between;
    margin-bottom: 16px; gap: 12px; flex-wrap: wrap;
  }
  .brand { font-size: 1.25rem; font-weight: 700; letter-spacing: -0.02em; }
  .badge {
    font-size: 0.78rem; padding: 3px 10px; border-radius: 999px;
    background: var(--surface); border: 1px solid var(--border); color: var(--muted);
  }
  .card {
    background: var(--surface); border: 1px solid var(--border);
    border-radius: var(--radius); padding: 18px; margin-bottom: 14px;
  }
  .hidden { display: none !important; }
  h2 { margin: 0 0 8px; font-size: 1.05rem; }
  p.muted { margin: 0 0 12px; color: var(--muted); font-size: 0.9rem; }
  .pin-row { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; }
  input[type="text"], input[type="password"] {
    width: 140px; padding: 10px 12px; font-size: 1.25rem; letter-spacing: 0.28em;
    text-align: center; border-radius: 8px; border: 1px solid var(--border);
    background: var(--surface-alt); color: var(--text); font-weight: 600;
  }
  button {
    padding: 9px 16px; border-radius: 8px; border: 1px solid transparent;
    background: var(--accent); color: #fff; font-weight: 600; font-size: 0.9rem;
    cursor: pointer; transition: background 0.12s ease;
  }
  button:hover { background: var(--accent-hover); }
  button:disabled { opacity: 0.55; cursor: not-allowed; }
  button.secondary {
    background: var(--surface-alt); color: var(--text); border-color: var(--border);
  }
  button.secondary:hover { background: var(--border); }
  .tabs { display: flex; gap: 8px; margin-bottom: 14px; }
  .tab {
    flex: 1; text-align: center; padding: 10px; border-radius: 8px;
    background: var(--surface-alt); border: 1px solid var(--border);
    color: var(--muted); font-weight: 600; cursor: pointer;
  }
  .tab.active { background: var(--accent); border-color: var(--accent); color: #fff; }
  .msg {
    margin-top: 10px; padding: 9px 12px; border-radius: 8px; font-size: 0.88rem;
  }
  .msg.error { background: var(--danger-bg); color: var(--danger); }
  .msg.ok { background: var(--ok-bg); color: var(--ok); }
  .list { display: flex; flex-direction: column; gap: 8px; }
  .item {
    display: flex; align-items: center; justify-content: space-between; gap: 12px;
    padding: 10px 12px; border-radius: 8px; background: var(--surface-alt);
    border: 1px solid var(--border);
  }
  .item-meta { min-width: 0; flex: 1; }
  .item-name { font-weight: 600; word-break: break-word; }
  .item-sub { font-size: 0.8rem; color: var(--muted); }
  .actions { display: flex; gap: 6px; flex-shrink: 0; flex-wrap: wrap; }
  .dropzone {
    border: 2px dashed var(--border); border-radius: 10px; padding: 24px 16px;
    text-align: center; background: var(--surface-alt); margin-bottom: 12px;
  }
  .dropzone.drag { border-color: var(--accent); }
  progress { width: 100%; height: 10px; margin-top: 8px; }
  .crumb { display: flex; align-items: center; gap: 8px; margin-bottom: 10px; flex-wrap: wrap; }
  .footer-bar { display: flex; justify-content: space-between; align-items: center; gap: 8px; margin-top: 8px; }
  .tiny { font-size: 0.8rem; color: var(--muted); }
</style>
</head>
<body>
<div class="wrap">
  <header>
    <div class="brand">SetuLAN · Windows</div>
    <div class="badge" id="statusBadge">100% Offline LAN</div>
  </header>

  <section class="card" id="pairCard">
    <h2>Pair with this PC</h2>
    <p class="muted">Enter the 4-digit PIN displayed in the SetuLAN desktop window.</p>
    <div class="pin-row">
      <input id="pinInput" type="text" inputmode="numeric" maxlength="4" placeholder="0000" autocomplete="off" />
      <button id="pairBtn" type="button">Connect</button>
    </div>
    <div id="pairMsg" class="msg error hidden"></div>
  </section>

  <section id="portalView" class="hidden">
    <div class="tabs">
      <div class="tab active" data-tab="download" id="tabDownload">Download from PC</div>
      <div class="tab" data-tab="upload" id="tabUpload">Upload to PC</div>
    </div>

    <div class="card" id="downloadPanel">
      <div class="crumb hidden" id="browseHeader">
        <button type="button" class="secondary" id="backBtn">Back</button>
        <span class="tiny" id="browsePath"></span>
        <button type="button" class="secondary" id="zipCurrentBtn">Download Folder (.zip)</button>
      </div>
      <div class="list" id="fileList"></div>
      <div id="downloadMsg" class="msg hidden"></div>
      <div class="footer-bar">
        <span class="tiny" id="autoOffText">Session active</span>
        <div>
          <button type="button" class="secondary" id="refreshBtn">Refresh</button>
          <button type="button" class="secondary" id="logoutBtn">Disconnect</button>
        </div>
      </div>
    </div>

    <div class="card hidden" id="uploadPanel">
      <h2>Send files to PC</h2>
      <p class="muted">Allowed: Photos, Videos, PDF, APK, ZIP, and .txt files. Executables (.exe, .bat, .ps1, .vbs, .cmd) are blocked.</p>
      <div class="dropzone" id="dropzone">
        <p style="margin:0 0 10px;">Select files or drag &amp; drop them here</p>
        <input type="file" id="fileInput" multiple />
      </div>
      <button type="button" id="uploadBtn">Upload Selected Files</button>
      <progress id="uploadProgress" value="0" max="100" class="hidden"></progress>
      <div id="uploadMsg" class="msg hidden"></div>
    </div>
  </section>
</div>

<script>
(() => {
  let token = sessionStorage.getItem("setulan_token") || "";
  let currentFolderId = null;
  let currentSubPath = "";

  const pairCard = document.getElementById("pairCard");
  const portalView = document.getElementById("portalView");
  const pinInput = document.getElementById("pinInput");
  const pairBtn = document.getElementById("pairBtn");
  const pairMsg = document.getElementById("pairMsg");
  const statusBadge = document.getElementById("statusBadge");
  const fileList = document.getElementById("fileList");
  const downloadMsg = document.getElementById("downloadMsg");
  const browseHeader = document.getElementById("browseHeader");
  const browsePath = document.getElementById("browsePath");
  const backBtn = document.getElementById("backBtn");
  const zipCurrentBtn = document.getElementById("zipCurrentBtn");
  const refreshBtn = document.getElementById("refreshBtn");
  const logoutBtn = document.getElementById("logoutBtn");
  const tabDownload = document.getElementById("tabDownload");
  const tabUpload = document.getElementById("tabUpload");
  const downloadPanel = document.getElementById("downloadPanel");
  const uploadPanel = document.getElementById("uploadPanel");
  const dropzone = document.getElementById("dropzone");
  const fileInput = document.getElementById("fileInput");
  const uploadBtn = document.getElementById("uploadBtn");
  const uploadProgress = document.getElementById("uploadProgress");
  const uploadMsg = document.getElementById("uploadMsg");

  function authHeaders(extra) {
    const h = Object.assign({}, extra || {});
    if (token) h["Authorization"] = "Bearer " + token;
    return h;
  }

  function formatBytes(b) {
    if (!b || b <= 0) return "0 B";
    const u = ["B", "KB", "MB", "GB", "TB"];
    let v = b, i = 0;
    while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
    return i === 0 ? (b + " B") : (v.toFixed(1) + " " + u[i]);
  }

  function showMessage(el, text, isError) {
    el.textContent = text;
    el.className = "msg " + (isError ? "error" : "ok");
    el.classList.remove("hidden");
  }

  function clearMessage(el) {
    el.classList.add("hidden");
    el.textContent = "";
  }

  function setPaired(paired) {
    pairCard.classList.toggle("hidden", paired);
    portalView.classList.toggle("hidden", !paired);
    statusBadge.textContent = paired ? "Paired" : "100% Offline LAN";
  }

  function clearSession() {
    token = "";
    currentFolderId = null;
    currentSubPath = "";
    sessionStorage.removeItem("setulan_token");
    setPaired(false);
  }

  async function pair() {
    clearMessage(pairMsg);
    const pin = pinInput.value.replace(/\D/g, "").slice(0, 4);
    if (pin.length !== 4) {
      showMessage(pairMsg, "Please enter a 4-digit PIN.", true);
      return;
    }
    pairBtn.disabled = true;
    try {
      const res = await fetch("/api/pair", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ pin })
      });
      const data = await res.json().catch(() => ({}));
      if (!res.ok) {
        let m = data.message || ("Pairing failed (HTTP " + res.status + ").");
        if (typeof data.attemptsRemaining === "number") {
          m += " (" + data.attemptsRemaining + " attempt(s) left)";
        }
        showMessage(pairMsg, m, true);
        return;
      }
      token = data.token || "";
      sessionStorage.setItem("setulan_token", token);
      pinInput.value = "";
      setPaired(true);
      await loadFiles();
    } catch {
      showMessage(pairMsg, "Could not reach SetuLAN server on the local network.", true);
    } finally {
      pairBtn.disabled = false;
    }
  }

  function renderItems(items, inFolder) {
    fileList.innerHTML = "";
    if (!items || items.length === 0) {
      const empty = document.createElement("p");
      empty.className = "muted";
      empty.textContent = inFolder ? "This folder is empty." : "No files are currently shared from this PC.";
      fileList.appendChild(empty);
      return;
    }
    items.forEach(item => {
      const row = document.createElement("div");
      row.className = "item";

      const meta = document.createElement("div");
      meta.className = "item-meta";

      const title = document.createElement("div");
      title.className = "item-name";
      title.textContent = item.name;

      const sub = document.createElement("div");
      sub.className = "item-sub";
      sub.textContent = item.isDirectory
        ? "Folder"
        : (item.category + " · " + formatBytes(item.size));

      meta.appendChild(title);
      meta.appendChild(sub);

      const actions = document.createElement("div");
      actions.className = "actions";

      if (item.isDirectory) {
        const openBtn = document.createElement("button");
        openBtn.type = "button";
        openBtn.className = "secondary";
        openBtn.textContent = "Open";
        openBtn.onclick = () => {
          if (inFolder) {
            browseFolder(currentFolderId, item.subPath);
          } else {
            browseFolder(item.id, "");
          }
        };

        const zipBtn = document.createElement("button");
        zipBtn.type = "button";
        zipBtn.textContent = "ZIP";
        zipBtn.onclick = () => {
          const targetId = inFolder ? currentFolderId : item.id;
          const subParam = inFolder && item.subPath ? "&sub=" + encodeURIComponent(item.subPath) : "";
          window.location.href = "/api/download-folder/" + encodeURIComponent(targetId)
            + "?token=" + encodeURIComponent(token) + subParam;
        };
        actions.appendChild(openBtn);
        actions.appendChild(zipBtn);
      } else {
        const dlBtn = document.createElement("button");
        dlBtn.type = "button";
        dlBtn.textContent = "Download";
        dlBtn.onclick = () => {
          const targetId = inFolder ? currentFolderId : item.id;
          const subParam = inFolder && item.subPath ? "&sub=" + encodeURIComponent(item.subPath) : "";
          window.location.href = "/api/download/" + encodeURIComponent(targetId)
            + "?token=" + encodeURIComponent(token) + subParam;
        };
        actions.appendChild(dlBtn);
      }

      row.appendChild(meta);
      row.appendChild(actions);
      fileList.appendChild(row);
    });
  }

  async function loadFiles() {
    clearMessage(downloadMsg);
    currentFolderId = null;
    currentSubPath = "";
    browseHeader.classList.add("hidden");
    try {
      const res = await fetch("/api/files", { headers: authHeaders() });
      if (res.status === 401) { clearSession(); return; }
      const data = await res.json();
      renderItems(data.files || [], false);
    } catch {
      showMessage(downloadMsg, "Unable to refresh shared files.", true);
    }
  }

  async function browseFolder(folderId, sub) {
    clearMessage(downloadMsg);
    try {
      const qs = sub ? ("?sub=" + encodeURIComponent(sub)) : "";
      const res = await fetch("/api/browse/" + encodeURIComponent(folderId) + qs, { headers: authHeaders() });
      if (res.status === 401) { clearSession(); return; }
      const data = await res.json();
      if (!res.ok) {
        showMessage(downloadMsg, data.message || "Could not open folder.", true);
        return;
      }
      currentFolderId = folderId;
      currentSubPath = data.subPath || "";
      browsePath.textContent = data.folderName + (currentSubPath ? " / " + currentSubPath : "");
      browseHeader.classList.remove("hidden");
      renderItems(data.items || [], true);
    } catch {
      showMessage(downloadMsg, "Failed to browse folder.", true);
    }
  }

  function uploadFiles(files) {
    clearMessage(uploadMsg);
    if (!files || files.length === 0) {
      showMessage(uploadMsg, "Choose at least one file to upload.", true);
      return;
    }
    const form = new FormData();
    for (const f of files) {
      form.append("file", f, f.name);
    }
    const xhr = new XMLHttpRequest();
    xhr.open("POST", "/api/upload");
    xhr.setRequestHeader("Authorization", "Bearer " + token);
    uploadProgress.classList.remove("hidden");
    uploadProgress.value = 0;
    uploadBtn.disabled = true;

    xhr.upload.onprogress = e => {
      if (e.lengthComputable) uploadProgress.value = Math.round((e.loaded / e.total) * 100);
    };
    xhr.onload = () => {
      uploadBtn.disabled = false;
      uploadProgress.classList.add("hidden");
      if (xhr.status === 401) { clearSession(); return; }
      let data = {};
      try { data = JSON.parse(xhr.responseText || "{}"); } catch {}
      if (xhr.status >= 200 && xhr.status < 300) {
        showMessage(uploadMsg, data.message || "Upload complete.", false);
        fileInput.value = "";
      } else {
        showMessage(uploadMsg, data.message || ("Upload rejected (HTTP " + xhr.status + ")."), true);
      }
    };
    xhr.onerror = () => {
      uploadBtn.disabled = false;
      uploadProgress.classList.add("hidden");
      showMessage(uploadMsg, "Upload failed due to a network error.", true);
    };
    xhr.send(form);
  }

  pairBtn.onclick = pair;
  pinInput.addEventListener("keydown", e => { if (e.key === "Enter") pair(); });
  refreshBtn.onclick = () => currentFolderId ? browseFolder(currentFolderId, currentSubPath) : loadFiles();
  backBtn.onclick = () => {
    if (!currentSubPath) { loadFiles(); return; }
    const idx = currentSubPath.lastIndexOf("/");
    const parent = idx >= 0 ? currentSubPath.slice(0, idx) : "";
    browseFolder(currentFolderId, parent);
  };
  zipCurrentBtn.onclick = () => {
    if (!currentFolderId) return;
    const subParam = currentSubPath ? "&sub=" + encodeURIComponent(currentSubPath) : "";
    window.location.href = "/api/download-folder/" + encodeURIComponent(currentFolderId)
      + "?token=" + encodeURIComponent(token) + subParam;
  };
  logoutBtn.onclick = async () => {
    try { await fetch("/api/logout", { method: "POST", headers: authHeaders() }); } catch {}
    clearSession();
  };
  tabDownload.onclick = () => {
    tabDownload.classList.add("active");
    tabUpload.classList.remove("active");
    downloadPanel.classList.remove("hidden");
    uploadPanel.classList.add("hidden");
  };
  tabUpload.onclick = () => {
    tabUpload.classList.add("active");
    tabDownload.classList.remove("active");
    uploadPanel.classList.remove("hidden");
    downloadPanel.classList.add("hidden");
  };
  uploadBtn.onclick = () => uploadFiles(fileInput.files);
  dropzone.addEventListener("dragover", e => { e.preventDefault(); dropzone.classList.add("drag"); });
  dropzone.addEventListener("dragleave", () => dropzone.classList.remove("drag"));
  dropzone.addEventListener("drop", e => {
    e.preventDefault();
    dropzone.classList.remove("drag");
    uploadFiles(e.dataTransfer.files);
  });

  if (token) {
    setPaired(true);
    loadFiles();
  }
})();
</script>
</body>
</html>
""";
}
