use std::{
    collections::HashMap,
    path::PathBuf,
    process::Stdio,
    sync::{
        Arc,
        atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering},
    },
    time::{Duration, Instant},
};

use serde_json::{Value, json};
use tokio::{
    io::{AsyncBufReadExt, AsyncWriteExt, BufReader},
    process::{Child, ChildStdin, Command},
    sync::{Mutex, mpsc, oneshot},
    time::timeout,
};
use uuid::Uuid;

type PendingRequests = Arc<Mutex<HashMap<u64, oneshot::Sender<Result<Value, String>>>>>;
type SessionSenders = Arc<Mutex<HashMap<String, mpsc::UnboundedSender<SdkNotification>>>>;
const TEXT_DELTA_PREFIX: &str = "DMS_TEXT_DELTA\t";

#[derive(Clone)]
pub struct DshSdkConfig {
    pub node: PathBuf,
    pub entry: PathBuf,
    pub profile: String,
    pub cwd: PathBuf,
    pub provider: String,
    pub model: String,
    pub max_tokens: u64,
    pub stream_patch: PathBuf,
    pub stream_plugin: PathBuf,
}

#[derive(Debug)]
pub struct PromptResult {
    pub text: String,
    pub first_text_after: Duration,
    pub total_time: Duration,
}

#[derive(Debug)]
enum SdkNotification {
    Event(Value),
    Status(String),
    TextDelta(String),
    Closed(String),
}

struct DshSdkInner {
    child: Mutex<Child>,
    stdin: Mutex<ChildStdin>,
    pending: PendingRequests,
    sessions: SessionSenders,
    next_id: AtomicU64,
    active_prompts: AtomicUsize,
    completed_prompts: AtomicUsize,
    poisoned: AtomicBool,
    closed: Arc<AtomicBool>,
    #[cfg(windows)]
    _job: std::os::windows::io::OwnedHandle,
}

#[derive(Clone)]
pub struct DshSdkClient {
    inner: Arc<DshSdkInner>,
}

impl DshSdkClient {
    pub async fn spawn(config: DshSdkConfig) -> Result<Self, String> {
        if !config.entry.is_file() {
            return Err(format!("DSH SDK 入口不存在：{}", config.entry.display()));
        }
        if !config.stream_patch.is_file() {
            return Err(format!(
                "DSH SDK 增量补丁不存在：{}",
                config.stream_patch.display()
            ));
        }
        if !config.stream_plugin.is_file() {
            return Err(format!(
                "DSH SDK 增量插件不存在：{}",
                config.stream_plugin.display()
            ));
        }
        let mut command = Command::new(&config.node);
        command
            .arg(&config.entry)
            .arg("--profile")
            .arg(&config.profile)
            .arg("--patch")
            .arg(&config.stream_patch)
            .current_dir(&config.cwd)
            .env("NO_COLOR", "1")
            .env("DOCPREVIEW_AI_STREAM_PLUGIN", &config.stream_plugin)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .kill_on_drop(true);

        #[cfg(windows)]
        {
            const CREATE_NO_WINDOW: u32 = 0x0800_0000;
            command.creation_flags(CREATE_NO_WINDOW);
        }

        let mut child = command.spawn().map_err(|error| {
            format!(
                "无法启动 DSH SDK（node={}, entry={}）：{error}",
                config.node.display(),
                config.entry.display()
            )
        })?;
        #[cfg(windows)]
        let job = match child.id().ok_or_else(|| "DSH SDK 进程没有 PID".to_string()) {
            Ok(pid) => create_windows_kill_job(pid)?,
            Err(error) => {
                let _ = child.kill().await;
                let _ = child.wait().await;
                return Err(error);
            }
        };
        let stdin = child
            .stdin
            .take()
            .ok_or_else(|| "无法写入 DSH SDK stdin".to_string())?;
        let stdout = child
            .stdout
            .take()
            .ok_or_else(|| "无法读取 DSH SDK stdout".to_string())?;
        let stderr = child.stderr.take();

        let pending: PendingRequests = Arc::new(Mutex::new(HashMap::new()));
        let sessions: SessionSenders = Arc::new(Mutex::new(HashMap::new()));
        let closed = Arc::new(AtomicBool::new(false));
        tokio::spawn(read_sdk_stdout(
            stdout,
            pending.clone(),
            sessions.clone(),
            closed.clone(),
        ));
        if let Some(stderr) = stderr {
            tokio::spawn(read_sdk_stderr(stderr, sessions.clone()));
        }

        let client = Self {
            inner: Arc::new(DshSdkInner {
                child: Mutex::new(child),
                stdin: Mutex::new(stdin),
                pending,
                sessions,
                next_id: AtomicU64::new(1),
                active_prompts: AtomicUsize::new(0),
                completed_prompts: AtomicUsize::new(0),
                poisoned: AtomicBool::new(false),
                closed,
                #[cfg(windows)]
                _job: job,
            }),
        };

        let initialize = json!({
            "cwd": config.cwd.to_string_lossy(),
            "provider": config.provider,
            "model": config.model,
            "maxTokens": config.max_tokens,
        });
        match timeout(
            Duration::from_secs(45),
            client.request("initialize", Some(initialize)),
        )
        .await
        {
            Ok(Ok(_)) => Ok(client),
            Ok(Err(error)) => {
                client.force_kill().await;
                Err(format!("DSH SDK initialize 失败：{error}"))
            }
            Err(_) => {
                client.force_kill().await;
                Err("DSH SDK initialize 超过 45 秒未完成".to_string())
            }
        }
    }

    pub fn should_restart(&self, max_completed: usize) -> bool {
        self.inner.closed.load(Ordering::Acquire)
            || (self.inner.active_prompts.load(Ordering::Acquire) == 0
                && (self.inner.poisoned.load(Ordering::Acquire)
                    || self.inner.completed_prompts.load(Ordering::Acquire) >= max_completed))
    }

    pub fn is_closed(&self) -> bool {
        self.inner.closed.load(Ordering::Acquire)
    }

    pub async fn stats(&self) -> Value {
        let pid = self.inner.child.lock().await.id();
        json!({
            "pid": pid,
            "activePrompts": self.inner.active_prompts.load(Ordering::Acquire),
            "completedPrompts": self.inner.completed_prompts.load(Ordering::Acquire),
            "closed": self.is_closed(),
            "poisoned": self.inner.poisoned.load(Ordering::Acquire),
        })
    }

    pub async fn prompt(
        &self,
        prompt: &str,
        max_duration: Duration,
        text_delta_tx: Option<mpsc::UnboundedSender<String>>,
    ) -> Result<PromptResult, String> {
        self.inner.active_prompts.fetch_add(1, Ordering::AcqRel);
        let result = self.prompt_inner(prompt, max_duration, text_delta_tx).await;
        self.inner.active_prompts.fetch_sub(1, Ordering::AcqRel);
        if result.is_err() {
            self.inner.poisoned.store(true, Ordering::Release);
        }
        if result.is_ok() {
            self.inner.completed_prompts.fetch_add(1, Ordering::AcqRel);
        }
        result
    }

    async fn prompt_inner(
        &self,
        prompt: &str,
        max_duration: Duration,
        text_delta_tx: Option<mpsc::UnboundedSender<String>>,
    ) -> Result<PromptResult, String> {
        if self.is_closed() {
            return Err("DSH SDK 进程已退出".to_string());
        }
        let session_id = format!("dms-{}", Uuid::new_v4());
        let (sender, mut receiver) = mpsc::unbounded_channel();
        self.inner
            .sessions
            .lock()
            .await
            .insert(session_id.clone(), sender);

        let started = Instant::now();
        let execution = async {
            let receipt = self
                .request(
                    "session/prompt",
                    Some(json!({
                        "sessionId": session_id,
                        "contentBlocks": [{"type": "text", "text": prompt}]
                    })),
                )
                .await?;
            if receipt.get("messageId").and_then(Value::as_str).is_none() {
                return Err(format!("DSH SDK 未返回 messageId：{receipt}"));
            }

            let mut texts = Vec::new();
            let mut first_text_after = None;
            loop {
                match receiver.recv().await {
                    Some(SdkNotification::Event(event)) => {
                        match event.get("type").and_then(Value::as_str) {
                            Some("assistant/message") => {
                                let message_texts = assistant_text_blocks(&event);
                                if !message_texts.is_empty() {
                                    first_text_after.get_or_insert_with(|| started.elapsed());
                                    texts.extend(message_texts);
                                }
                            }
                            Some("turn/end") => {
                                let failed = event
                                    .pointer("/data/reason")
                                    .and_then(Value::as_str)
                                    .map(|reason| reason == "failed")
                                    .unwrap_or(false);
                                if failed && texts.is_empty() {
                                    return Err(format!(
                                        "DSH SDK 轮次失败：{}",
                                        event
                                            .pointer("/data/reason")
                                            .cloned()
                                            .unwrap_or(Value::Null)
                                    ));
                                }
                                break;
                            }
                            _ => {}
                        }
                    }
                    Some(SdkNotification::Status(status)) if status == "idle" => {}
                    Some(SdkNotification::Status(_)) => {}
                    Some(SdkNotification::TextDelta(text)) => {
                        first_text_after.get_or_insert_with(|| started.elapsed());
                        if let Some(sender) = text_delta_tx.as_ref() {
                            let _ = sender.send(text);
                        }
                    }
                    Some(SdkNotification::Closed(error)) => return Err(error),
                    None => return Err("DSH SDK 通知通道已关闭".to_string()),
                }
            }
            let text = texts.join("\n");
            if text.trim().is_empty() {
                self.inner.poisoned.store(true, Ordering::Release);
                return Err("DSH SDK 没有返回可显示的文本".to_string());
            }
            Ok(PromptResult {
                text,
                first_text_after: first_text_after.unwrap_or_else(|| started.elapsed()),
                total_time: started.elapsed(),
            })
        };

        let result = match timeout(max_duration, execution).await {
            Ok(result) => result,
            Err(_) => {
                self.inner.poisoned.store(true, Ordering::Release);
                Err(format!(
                    "DSH SDK 片段超过 {} 秒未完成",
                    max_duration.as_secs()
                ))
            }
        };
        self.inner.sessions.lock().await.remove(&session_id);
        result
    }

    async fn request(&self, method: &str, params: Option<Value>) -> Result<Value, String> {
        if self.is_closed() {
            return Err("DSH SDK 进程已退出".to_string());
        }
        let id = self.inner.next_id.fetch_add(1, Ordering::Relaxed);
        let (sender, receiver) = oneshot::channel();
        self.inner.pending.lock().await.insert(id, sender);
        let mut frame = json!({"jsonrpc": "2.0", "id": id, "method": method});
        if let Some(params) = params {
            frame["params"] = params;
        }
        let mut line = serde_json::to_vec(&frame)
            .map_err(|error| format!("序列化 DSH SDK 请求失败：{error}"))?;
        line.push(b'\n');
        let write_result = {
            let mut stdin = self.inner.stdin.lock().await;
            async {
                stdin.write_all(&line).await?;
                stdin.flush().await
            }
            .await
        };
        if let Err(error) = write_result {
            self.inner.pending.lock().await.remove(&id);
            return Err(format!("写入 DSH SDK 请求失败：{error}"));
        }
        receiver
            .await
            .map_err(|_| "DSH SDK RPC 响应通道已关闭".to_string())?
    }

    pub async fn shutdown(&self) {
        self.inner.closed.store(true, Ordering::Release);
        let id = self.inner.next_id.fetch_add(1, Ordering::Relaxed);
        let frame = json!({"jsonrpc": "2.0", "id": id, "method": "shutdown"});
        if let Ok(mut line) = serde_json::to_vec(&frame) {
            line.push(b'\n');
            let mut stdin = self.inner.stdin.lock().await;
            let _ = stdin.write_all(&line).await;
            let _ = stdin.flush().await;
        }
        let mut child = self.inner.child.lock().await;
        if timeout(Duration::from_secs(3), child.wait()).await.is_err() {
            let _ = child.kill().await;
            let _ = child.wait().await;
        }
    }

    async fn force_kill(&self) {
        let mut child = self.inner.child.lock().await;
        let _ = child.kill().await;
        let _ = child.wait().await;
    }
}

#[cfg(windows)]
fn create_windows_kill_job(process_id: u32) -> Result<std::os::windows::io::OwnedHandle, String> {
    use std::{
        mem::size_of,
        os::windows::io::{FromRawHandle, OwnedHandle},
        ptr::null,
    };
    use windows_sys::Win32::{
        Foundation::{CloseHandle, HANDLE},
        System::{
            JobObjects::{
                AssignProcessToJobObject, CreateJobObjectW, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JobObjectExtendedLimitInformation,
                SetInformationJobObject,
            },
            Threading::{OpenProcess, PROCESS_SET_QUOTA, PROCESS_TERMINATE},
        },
    };

    unsafe {
        let raw_job = CreateJobObjectW(null(), null());
        if raw_job.is_null() {
            return Err("创建 DSH SDK Job Object 失败".to_string());
        }
        let job = OwnedHandle::from_raw_handle(raw_job as _);
        let mut limits = JOBOBJECT_EXTENDED_LIMIT_INFORMATION::default();
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if SetInformationJobObject(
            raw_job,
            JobObjectExtendedLimitInformation,
            &limits as *const _ as *const _,
            size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
        ) == 0
        {
            return Err("配置 DSH SDK Kill-on-Job-Close 失败".to_string());
        }

        let process: HANDLE = OpenProcess(PROCESS_SET_QUOTA | PROCESS_TERMINATE, 0, process_id);
        if process.is_null() {
            return Err("打开 DSH SDK 进程句柄失败".to_string());
        }
        let assigned = AssignProcessToJobObject(raw_job, process);
        CloseHandle(process);
        if assigned == 0 {
            return Err("将 DSH SDK 加入 Job Object 失败".to_string());
        }
        Ok(job)
    }
}

async fn read_sdk_stdout(
    stdout: tokio::process::ChildStdout,
    pending: PendingRequests,
    sessions: SessionSenders,
    closed: Arc<AtomicBool>,
) {
    let mut lines = BufReader::new(stdout).lines();
    loop {
        match lines.next_line().await {
            Ok(Some(line)) => {
                let Ok(value) = serde_json::from_str::<Value>(&line) else {
                    continue;
                };
                if let Some(id) = value.get("id").and_then(Value::as_u64) {
                    if let Some(sender) = pending.lock().await.remove(&id) {
                        let result = match value.get("error") {
                            Some(error) => Err(format_rpc_error(error)),
                            None => Ok(value.get("result").cloned().unwrap_or(Value::Null)),
                        };
                        let _ = sender.send(result);
                    }
                    continue;
                }
                let Some(method) = value.get("method").and_then(Value::as_str) else {
                    continue;
                };
                let Some(params) = value.get("params") else {
                    continue;
                };
                let Some(session_id) = params.get("sessionId").and_then(Value::as_str) else {
                    continue;
                };
                let notification = match method {
                    "session.event" => params
                        .get("event")
                        .cloned()
                        .map(SdkNotification::Event)
                        .unwrap_or(SdkNotification::Closed(
                            "DSH SDK session.event 缺少 event".to_string(),
                        )),
                    "session.status" => SdkNotification::Status(
                        params
                            .get("status")
                            .and_then(Value::as_str)
                            .unwrap_or("unknown")
                            .to_string(),
                    ),
                    _ => continue,
                };
                if let Some(sender) = sessions.lock().await.get(session_id) {
                    let _ = sender.send(notification);
                }
            }
            Ok(None) => break,
            Err(error) => {
                closed.store(true, Ordering::Release);
                fail_pending(
                    &pending,
                    &sessions,
                    format!("读取 DSH SDK stdout 失败：{error}"),
                )
                .await;
                return;
            }
        }
    }
    closed.store(true, Ordering::Release);
    fail_pending(
        &pending,
        &sessions,
        "DSH SDK 进程已退出或 stdout 已关闭".to_string(),
    )
    .await;
}

async fn read_sdk_stderr(stderr: tokio::process::ChildStderr, sessions: SessionSenders) {
    let mut lines = BufReader::new(stderr).lines();
    while let Ok(Some(line)) = lines.next_line().await {
        if line.trim().is_empty() {
            continue;
        }
        if let Some((session_id, text, _block_index)) = parse_text_delta_line(&line) {
            if let Some(sender) = sessions.lock().await.get(&session_id) {
                let _ = sender.send(SdkNotification::TextDelta(text));
            }
            continue;
        }
        tracing::debug!(target: "docpreview_gateway::dsh_sdk", "%line");
    }
}

async fn fail_pending(pending: &PendingRequests, sessions: &SessionSenders, message: String) {
    let requests = std::mem::take(&mut *pending.lock().await);
    for sender in requests.into_values() {
        let _ = sender.send(Err(message.clone()));
    }
    let sessions = std::mem::take(&mut *sessions.lock().await);
    for sender in sessions.into_values() {
        let _ = sender.send(SdkNotification::Closed(message.clone()));
    }
}

fn assistant_text_blocks(event: &Value) -> Vec<String> {
    event
        .pointer("/data/message/content")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
        .filter(|block| block.get("type").and_then(Value::as_str) == Some("text"))
        .filter_map(|block| block.get("text").and_then(Value::as_str))
        .filter(|text| !text.trim().is_empty())
        .map(str::to_string)
        .collect()
}

fn parse_text_delta_line(line: &str) -> Option<(String, String, Option<u64>)> {
    let payload = line.strip_prefix(TEXT_DELTA_PREFIX)?;
    let value = serde_json::from_str::<Value>(payload).ok()?;
    let session_id = value.get("sessionId")?.as_str()?.to_string();
    let text = value.get("text")?.as_str()?.to_string();
    if session_id.trim().is_empty() || text.is_empty() {
        return None;
    }
    let block_index = value.get("index").and_then(Value::as_u64);
    Some((session_id, text, block_index))
}

fn format_rpc_error(error: &Value) -> String {
    let code = error
        .get("code")
        .and_then(Value::as_i64)
        .map(|value| value.to_string())
        .unwrap_or_else(|| "unknown".to_string());
    let message = error
        .get("message")
        .and_then(Value::as_str)
        .unwrap_or("DSH SDK RPC 错误");
    format!("{message}（code={code}）")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn extracts_only_visible_assistant_text() {
        let event = json!({
            "type": "assistant/message",
            "data": {
                "message": {
                    "content": [
                        {"type": "reasoning", "text": "hidden"},
                        {"type": "text", "text": "可见结果"},
                        {"type": "text", "text": ""}
                    ]
                }
            }
        });
        assert_eq!(assistant_text_blocks(&event), vec!["可见结果"]);
    }

    #[test]
    fn formats_json_rpc_errors_without_payload_dump() {
        let error = json!({"code": -32601, "message": "unknown method", "data": {"secret": "x"}});
        assert_eq!(format_rpc_error(&error), "unknown method（code=-32601）");
    }

    #[test]
    fn parses_only_identified_visible_text_delta_lines() {
        let line = format!(
            "{TEXT_DELTA_PREFIX}{}",
            json!({
                "sessionId": "session-1",
                "text": "第一段",
                "index": 2
            })
        );

        assert_eq!(
            parse_text_delta_line(&line),
            Some(("session-1".to_string(), "第一段".to_string(), Some(2)))
        );
        assert_eq!(parse_text_delta_line("ordinary stderr"), None);
    }
}
