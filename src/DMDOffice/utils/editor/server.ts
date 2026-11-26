import { converter } from "./x2t";
import { MockSocket } from "./socket";
import { User, Participant, AscSaveTypes, ServerOptions } from "./types";
import { emptyDocx, emptyPdf, emptyPptx, emptyXlsx } from "./empty";
import { getDocumentType, getFileExt } from "./utils";
import { allPlugins, featuredPlugins, getPluginsData } from "./plugins";

export interface EditorSaveDetail {
  size: number;
  detail: Record<string, unknown>;
}

export type EditorSaveHandler = (
  data: Uint8Array,
  title: string,
) => Promise<EditorSaveDetail>;

function mergeBuffers(buffers: Uint8Array[]) {
  const totalLength = buffers.reduce((acc, buffer) => acc + buffer.length, 0);
  const mergedBuffer = new Uint8Array(totalLength);
  let offset = 0;
  for (const buffer of buffers) {
    mergedBuffer.set(buffer, offset);
    offset += buffer.length;
  }
  return mergedBuffer;
}

function randomId() {
  return Math.random().toString(36).substring(2, 9);
}

function getUrl(data: Uint8Array, type?: string) {
  const blob = new Blob([data as Uint8Array<ArrayBuffer>], {
    type: type || "application/octet-stream",
  });
  return URL.createObjectURL(blob);
}

export class EditorServer {
  private id = "";
  private socket: MockSocket | null = null;
  private sessionId: string = "session-id";
  private user: User = {
    id: "uid",
    name: "Me",
  };
  private client = {
    buildVersion: "9.3.0",
    buildNumber: 8,
  };
  private participants: Participant[] = [];
  private syncChangesIndex = 0;
  private loadPromise: Promise<void> | null = null;

  private file: File | null = null;
  private fileType: string = "docx";
  private title: string = "";
  private writeUrl: string = "";
  private baseSha256: string = "";
  private saveHandler: EditorSaveHandler | null = null;
  private fsMap: Map<string, Uint8Array> = new Map();
  private urlsMap: Map<string, string> = new Map();

  private downloadId: string = "";
  private downloadParts: Uint8Array[] = [];

  private options: ServerOptions = {};

  constructor(options: ServerOptions = {}) {
    this.options = options;
    this.send = this.send.bind(this);
    this.handleConnect = this.handleConnect.bind(this);
    this.handleMessage = this.handleMessage.bind(this);
  }

  async open(
    file: File,
    { fileType, fileName }: { fileType?: string; fileName?: string } = {},
  ) {
    this.saveHandler = null;
    this.baseSha256 = "";
    const title = fileName || file.name;
    this.fileType = fileType || getFileExt(file.name) || "docx";
    const documentType = getDocumentType(this.fileType);
    this.id = randomId();
    this.file = file;
    this.title = title;
    const buffer = await file.arrayBuffer();
    this.loadPromise = this.loadDocument(buffer, this.fileType);

    return {
      id: this.id,
      documentType,
    };
  }

  async restoreDocumentBytes(
    data: ArrayBuffer,
    {
      fileType = this.fileType,
      fileName = this.title,
    }: { fileType?: string; fileName?: string } = {},
  ) {
    this.baseSha256 = "";
    this.fileType = fileType || getFileExt(fileName) || "docx";
    this.title = fileName;
    this.file = new File([data], fileName, {
      type:
        this.fileType === "xlsx"
          ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
          : this.fileType === "pptx"
            ? "application/vnd.openxmlformats-officedocument.presentationml.presentation"
            : this.fileType === "pdf"
              ? "application/pdf"
              : "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
    });
    this.loadPromise = this.loadDocument(data, this.fileType);
    await this.loadPromise;
  }

  openNew(fileType?: string, title?: string) {
    this.saveHandler = null;
    this.baseSha256 = "";
    this.fileType = fileType || "docx";
    // TODO: should generate new id?
    this.id = this.id || randomId();
    this.title = title || `New Document.${this.fileType}`;
    const documentType = getDocumentType(this.fileType);

    let binData: Uint8Array | null = null;

    switch (documentType) {
      case "word":
        binData = Uint8Array.from(emptyDocx, (v) => v.charCodeAt(0));
        break;
      case "cell":
        binData = Uint8Array.from(emptyXlsx, (v) => v.charCodeAt(0));
        break;
      case "slide":
        binData = Uint8Array.from(emptyPptx, (v) => v.charCodeAt(0));
        break;
      case "pdf":
        binData = Uint8Array.from(emptyPdf, (v) => v.charCodeAt(0));
        break;
    }

    if (!binData) {
      throw new Error("Failed to create new document");
    }

    this.fsMap.set("Editor.bin", binData);
    this.urlsMap.set("Editor.bin", getUrl(binData));

    return {
      id: this.id,
      documentType: documentType,
    };
  }

  async openUrl(
    url: string,
    {
      fileType,
      fileName,
      writeUrl,
      loader = (url: string) => fetch(url).then((res) => res.arrayBuffer()),
    }: {
      fileType?: string;
      fileName?: string;
      writeUrl?: string;
      loader?: (url: string) => Promise<ArrayBuffer>;
    } = {},
  ) {
    this.saveHandler = null;
    this.baseSha256 = "";
    const title = fileName || decodeURIComponent(url.split("/").pop() || "Document")
    this.fileType = fileType || getFileExt(title) || "docx";
    const documentType = getDocumentType(this.fileType);
    this.id = randomId();
    this.title = title;
    this.writeUrl = writeUrl || "";
    if (this.writeUrl) {
      const target = new URL(this.writeUrl, location.origin);
      if (target.origin !== location.origin) {
        throw new Error("writeUrl must use the current origin");
      }
      this.writeUrl = target.href;
    }
    this.loadPromise = this.loadDocument(() => loader(url), this.fileType);

    return {
      id: this.id,
      documentType,
    };
  }

  getDocument() {
    if (!this.id) {
      this.openNew();
    }

    return {
      fileType: this.fileType,
      key: this.id,
      title: this.title,
      url: "/" + this.id,
    };
  }

  rotateDocumentKey() {
    this.id = randomId();
    return this.id;
  }

  getUser() {
    return this.user;
  }

  setBaseSha256(value: string | null | undefined) {
    const normalized = value
      ?.trim()
      .replace(/^W\//i, "")
      .replace(/^"|"$/g, "")
      .toLowerCase();
    this.baseSha256 =
      normalized && /^[0-9a-f]{64}$/.test(normalized) ? normalized : "";
  }

  async getEditorBin() {
    if (this.loadPromise) {
      await this.loadPromise;
    }
    const buffer = this.fsMap.get("Editor.bin");
    if (!buffer) {
      throw new Error("Editor.bin is not ready");
    }
    return buffer;
  }

  getEditorMediaUrls() {
    return Object.fromEntries(
      [...this.urlsMap].filter(([name]) => name !== "Editor.bin"),
    );
  }

  async convertEditorBin(
    data: string | Uint8Array | ArrayBuffer | number[],
    formatTo?: number,
    targetName?: string,
  ) {
    const title = targetName || this.title;
    const extension = title.includes(".") ? getFileExt(title) : "";
    const targetType =
      /^[a-z0-9]+$/i.test(extension) && extension.length <= 8
        ? extension
        : this.fileType;
    const fileTo = "doc." + targetType;
    let input: Uint8Array;
    if (typeof data === "string") {
      const payload = data.includes(",") ? data.split(",").pop()! : data;
      try {
        input = Uint8Array.from(atob(payload), (char) => char.charCodeAt(0));
      } catch {
        input = new TextEncoder().encode(data);
      }
    } else if (data instanceof Uint8Array) {
      input = data;
    } else if (data instanceof ArrayBuffer) {
      input = new Uint8Array(data);
    } else {
      input = Uint8Array.from(data);
    }
    const { output } = await converter.convert({
      data: input.buffer.slice(
        input.byteOffset,
        input.byteOffset + input.byteLength,
      ) as ArrayBuffer,
      fileFrom: "from.bin",
      fileTo,
      formatTo,
      media: Object.fromEntries(this.fsMap),
    });
    if (!output) {
      throw new Error("保存转换失败");
    }
    const bytes = new Uint8Array(output);
    const contentTypes: Record<string, string> = {
      docx: "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
      xlsx: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
      pptx: "application/vnd.openxmlformats-officedocument.presentationml.presentation",
      pdf: "application/pdf",
    };
    return {
      bytes,
      title,
      fileType: targetType,
      contentType: contentTypes[targetType] || "application/octet-stream",
    };
  }

  async saveEditorBin(
    data: string | Uint8Array | ArrayBuffer | number[],
    formatTo?: number,
    targetName?: string,
  ) {
    if (!this.writeUrl && !this.saveHandler) {
      throw new Error("writeUrl is not configured");
    }
    const converted = await this.convertEditorBin(data, formatTo, targetName);
    const { bytes, title, contentType } = converted;
    if (this.saveHandler) {
      return await this.saveHandler(bytes, title);
    }
    const headers = new Headers({
      "Content-Type": contentType,
    });
    if (this.baseSha256) {
      headers.set("If-Match", `"${this.baseSha256}"`);
    }
    const response = await fetch(this.writeUrl, {
      method: "PUT",
      headers,
      body: new Blob([bytes as Uint8Array<ArrayBuffer>]),
    });
    const responseText = await response.text();
    let detail: Record<string, unknown> = {};
    try {
      detail = responseText ? JSON.parse(responseText) : {};
    } catch {
      detail = {};
    }
    if (!response.ok) {
      const detailMessage =
        typeof detail.message === "string" ? ` ${detail.message}` : "";
      throw new Error(
        response.status === 409
          ? "保存冲突：另一位用户已更新文档，本次修改未写入服务器。"
          : response.status === 428
            ? "保存被阻止：页面缺少当前版本信息，请重新载入最新版后再保存。"
          : `write failed: ${response.status}${detailMessage || ` ${responseText.slice(0, 300)}`}`,
      );
    }
    if (typeof detail.sha256 === "string") {
      this.setBaseSha256(detail.sha256);
    }
    return { size: bytes.byteLength, detail };
  }

  setSaveHandler(handler: EditorSaveHandler | null) {
    this.saveHandler = handler;
  }

  private async loadDocument(
    buffer: ArrayBuffer | (() => Promise<ArrayBuffer>),
    fileType: string,
  ) {
    if (typeof buffer == "function") {
      buffer = await buffer();
    }
    let output: Uint8Array | null = null;
    let media: { [key: string]: Uint8Array } = {};

    if (fileType == "pdf") {
      output = new Uint8Array(buffer);
    } else {
      const started = performance.now();
      const result = await converter.convert({
        data: buffer,
        fileFrom: "doc." + fileType,
        fileTo: "Editor.bin",
      });
      console.info("[EditorServer] converted", {
        fileType,
        sourceBytes: buffer.byteLength,
        outputBytes: result.output?.byteLength ?? 0,
        media: Object.keys(result.media).length,
        mediaNames: Object.keys(result.media).slice(0, 12),
        ms: Math.round(performance.now() - started),
      });
      output = result.output;
      media = result.media;
    }

    if (!output) {
      throw new Error("Failed to convert file");
    }

    if (this.urlsMap.size > 0) {
      this.urlsMap.forEach((url) => URL.revokeObjectURL(url));
    }
    this.fsMap.set("Editor.bin", output);
    this.urlsMap.set("Editor.bin", getUrl(output));
    for (const name in media) {
      this.addMedia(name, media[name]);
    }
  }

  private addMedia(name: string, data: Uint8Array) {
    const pathname = "media/" + name;
    const url = getUrl(data);
    this.fsMap.set(pathname, data);
    this.urlsMap.set(pathname, url);
    return url;
  }

  setClient(info: Partial<typeof this.client>) {
    this.client = {
      ...this.client,
      ...info,
    };
  }

  handleConnect({ socket }: { socket: MockSocket }) {
    this.socket = socket;
    const { send, sessionId, client } = this;

    this.participants = [
      {
        connectionId: this.sessionId,
        encrypted: false,
        id: this.user.id,
        idOriginal: this.user.id,
        indexUser: 1,
        isCloseCoAuthoring: false,
        isLiveViewer: false,
        username: this.user.name,
        view: false,
      },
    ];

    socket.server.on("message", this.handleMessage);

    send({
      maxPayload: 100000000,
      pingInterval: 25000,
      pingTimeout: 20000,
      sid: sessionId,
      upgrades: [],
    });

    send({
      type: "license",
      license: {
        type: 3,
        buildNumber: client.buildNumber,
        buildVersion: client.buildVersion,
        light: false,
        mode: 0,
        rights: 1,
        protectionSupport: true,
        isAnonymousSupport: true,
        liveViewerSupport: true,
        branding: false,
        customization: true,
        advancedApi: false,
      },
    });
  }

  handleDisconnect({ socket }: { socket: MockSocket }) {
    void socket;
    this.socket = null;
  }

  send(...msg: unknown[]) {
    if (!this.socket) {
      console.error("Socket is not connected");
      return;
    }
    this.socket.server.emit("message", ...msg);
  }

  async handleMessage(msg: Record<string, string>, ...args: unknown[]) {
    void args;

    const { send, sessionId, participants, user, client } = this;
    const type =
      typeof msg === "object" && msg && "type" in msg ? msg.type : null;
    switch (type) {
      case "auth":
        const changes: unknown[] = [];
        send({
          type: "authChanges",
          changes: changes,
        });
        send({
          type: "auth",
          result: 1,
          sessionId: sessionId,
          participants: participants,
          locks: [],
          //   changes: changes,
          //   changesIndex: 0,
          indexUser: 1,
          buildVersion: client.buildVersion || "9.3.0",
          buildNumber: client.buildNumber || 9,
          licenseType: 3,
          editorType: 2,
          mode: "edit",
          permissions: {
            comment: true,
            chat: true,
            download: true,
            edit: true,
            fillForms: false,
            modifyFilter: true,
            protect: true,
            print: true,
            review: false,
            copy: true,
          },
        });

        try {
          if (this.loadPromise) {
            await this.loadPromise;
          }
          send({
            type: "documentOpen",
            data: {
              type: "open",
              status: "ok",
              data: {
                ...Object.fromEntries(this.urlsMap),
              },
            },
          });
        } catch (err) {
          console.error(err);
          // TODO: send error message
          send({
            type: "documentOpen",
            data: {
              type: "open",
              status: "ok",
              data: {
                "Editor.bin": "",
              },
            },
          });
        }
        break;
      case "isSaveLock":
        send({
          type: "saveLock",
          saveLock: false,
        });
        break;
      case "saveChanges":
        send({
          type: "unSaveLock",
          index: -1,
          syncChangesIndex: ++this.syncChangesIndex,
          time: +new Date(),
        });
        break;
      case "getLock":
        send({
          type: "getLock",
          locks: {
            [msg.block]: {
              time: +new Date(),
              user: user?.id,
              block: msg.block,
            },
          },
        });
        send({
          type: "releaseLock",
          locks: {
            [msg.block]: {
              time: +new Date(),
              user: user?.id,
              block: msg.block,
            },
          },
        });
        break;
    }
  }

  async handleRequest(req: Request) {
    const u = new URL(req.url);

    const { id: key, send } = this;
    // console.log("[msg] server: ", u, key);

    if (u.pathname.endsWith("/downloadas/" + key)) {
      const cmd = JSON.parse(u.searchParams.get("cmd") || "{}");
      const buffer = await req.arrayBuffer();

      const fileTo = "doc." + cmd.title.split(".").pop();
      let formatTo = cmd.outputformat;
      if (!formatTo && fileTo.endsWith(".pdf")) {
        formatTo = 513;
      }

      const download = async () => {
        const input = mergeBuffers(this.downloadParts);
        let fileFrom = "from.bin";
        if (cmd.format == "pdf") {
          fileFrom = "from.pdf";
        }

        let { output } = await converter.convert({
          data: input.buffer,
          fileFrom: fileFrom,
          fileTo: fileTo,
          formatTo: formatTo,
          media: Object.fromEntries(this.fsMap),
        });
        if (!output && cmd.format == "pdf") {
          output = input;
        }
        if (!output) {
          console.error("Conversion failed");
          // TODO: error message
          return { status: "error" };
        }
        const bytes = new Uint8Array(output);
        const targetName = cmd.title || this.title;
        const targetExtension = getFileExt(targetName);

        if (this.writeUrl && targetExtension === this.fileType) {
          const contentTypes: Record<string, string> = {
            docx: "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            xlsx: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            pptx: "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            pdf: "application/pdf",
          };
          const requestHeaders = new Headers({
            "Content-Type":
              contentTypes[targetExtension] || "application/octet-stream",
          });
          if (this.baseSha256) {
            requestHeaders.set("If-Match", `"${this.baseSha256}"`);
          }
          const response = await fetch(this.writeUrl, {
            method: "PUT",
            headers: requestHeaders,
            body: new Blob([bytes as Uint8Array<ArrayBuffer>]),
          });
          const responseText = await response.text();
          let detail: Record<string, unknown> = {};
          try {
            detail = responseText ? JSON.parse(responseText) : {};
          } catch {
            detail = {};
          }
          if (!response.ok) {
            const detailMessage =
              typeof detail.message === "string" ? ` ${detail.message}` : "";
            throw new Error(
              response.status === 409
                ? "保存冲突：另一位用户已更新文档，本次修改未写入服务器。"
                : response.status === 428
                  ? "保存被阻止：页面缺少当前版本信息，请重新载入最新版后再保存。"
                : `write failed: ${response.status}${detailMessage || ` ${responseText.slice(0, 300)}`}`,
            );
          }
          if (typeof detail.sha256 === "string") {
            this.setBaseSha256(detail.sha256);
          }
          window.parent.postMessage(
            {
              source: "dms-office",
              type: "saved",
              size: bytes.byteLength,
              detail,
            },
            location.origin,
          );
          return { status: "ok" };
        }

        const blob = new Blob([bytes as Uint8Array<ArrayBuffer>]);
        const url = URL.createObjectURL(blob);
        const a = document.createElement("a");
        a.href = url;
        a.download = targetName || "test.docx";
        a.click();
        URL.revokeObjectURL(url);

        return { status: "ok" };
      };

      let result = {
        status: "ok",
      };

      switch (cmd.savetype) {
        case AscSaveTypes.PartStart:
          this.downloadId = "_" + Math.round(Math.random() * 1000);
          this.downloadParts = [new Uint8Array(buffer)];
          break;
        case AscSaveTypes.Part:
          this.downloadParts.push(new Uint8Array(buffer));
          break;
        case AscSaveTypes.Complete:
          this.downloadParts.push(new Uint8Array(buffer));
          result = await download();
          this.downloadParts = [];
          break;
        case AscSaveTypes.CompleteAll:
          this.downloadId = "_" + Math.round(Math.random() * 1000);
          this.downloadParts = [new Uint8Array(buffer)];
          result = await download();
          this.downloadParts = [];
          break;
      }

      setTimeout(() => {
        send({
          type: "documentOpen",
          data: {
            type: "save",
            // status: "ok",
            status: result.status,
            data: "data:,",
            filetype: "pptx",
          },
        });
      }, 100);

      return Response.json({
        status: result.status,
        type: "save",
        data: this.downloadId,
      });
    }

    if (u.pathname.endsWith("/upload/" + key)) {
      const buffer = await req.arrayBuffer();
      const data = new Uint8Array(buffer);
      const filename = Date.now() + ".png";
      const pathname = "media/" + filename;
      const url = this.addMedia(filename, data);
      return Response.json({ [pathname]: url });
    }

    if (u.pathname == "/plugins.json") {
      const state = this.options.getState?.();
      if (state?.plugins == "none") {
        return Response.json({ url: "", pluginsData: [], autostart: [] });
      }
      if (state?.plugins == "all") {
        return Response.json(getPluginsData(allPlugins));
      }
      return Response.json(getPluginsData(featuredPlugins));
    }

    return null;
  }
}
