use base64::Engine;
use serde_json::{Map, Value};
use std::collections::HashSet;
use uuid::Uuid;

pub const MAX_JSON_BYTES: usize = 1024 * 1024;
pub const MAX_JSON_DEPTH: usize = 32;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ContractError(pub String);

impl std::fmt::Display for ContractError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for ContractError {}

pub type ContractResult<T> = Result<T, ContractError>;

/// Strict JSON parser matching V1 `BackendJson.ParseStrict`:
/// - Non-empty, `<= 1 MiB`
/// - Valid UTF-8 (no BOM tolerated in strict parser)
/// - No comments, no trailing commas
/// - Max nesting depth 32
/// - Rejects duplicate object keys at any nesting level
pub fn parse_strict(bytes: &[u8], what: &str) -> ContractResult<Value> {
    if bytes.is_empty() {
        return Err(ContractError(format!("{what}：内容为空。")));
    }
    if bytes.len() > MAX_JSON_BYTES {
        return Err(ContractError(format!(
            "{what}：超过 {MAX_JSON_BYTES} 字节上限。"
        )));
    }
    let text = std::str::from_utf8(bytes)
        .map_err(|_| ContractError(format!("{what}：不是合法 UTF-8。")))?;

    // First pass: validate strict RFC 8259 grammar, max depth, and duplicate keys.
    let mut scanner = StrictScanner::new(text.as_bytes(), what);
    scanner.skip_ws();
    scanner.scan_value(0)?;
    scanner.skip_ws();
    if scanner.pos != scanner.input.len() {
        return Err(ContractError(format!("{what}：JSON 末尾存在多余内容。")));
    }

    serde_json::from_str(text)
        .map_err(|e| ContractError(format!("{what}：JSON 解析失败（{e}）。")))
}

struct StrictScanner<'a> {
    input: &'a [u8],
    pos: usize,
    what: &'a str,
}

impl<'a> StrictScanner<'a> {
    fn new(input: &'a [u8], what: &'a str) -> Self {
        Self {
            input,
            pos: 0,
            what,
        }
    }

    fn peek(&self) -> Option<u8> {
        self.input.get(self.pos).copied()
    }

    fn skip_ws(&mut self) {
        while let Some(b) = self.peek() {
            if matches!(b, b' ' | b'\t' | b'\r' | b'\n') {
                self.pos += 1;
            } else {
                break;
            }
        }
    }

    fn scan_value(&mut self, depth: usize) -> ContractResult<()> {
        if depth > MAX_JSON_DEPTH {
            return Err(ContractError(format!(
                "{}：JSON 嵌套超过最大深度 {}。",
                self.what, MAX_JSON_DEPTH
            )));
        }
        self.skip_ws();
        match self.peek() {
            Some(b'{') => self.scan_object(depth + 1),
            Some(b'[') => self.scan_array(depth + 1),
            Some(b'"') => {
                let _ = self.scan_string()?;
                Ok(())
            }
            Some(b't') => self.expect_literal(b"true"),
            Some(b'f') => self.expect_literal(b"false"),
            Some(b'n') => self.expect_literal(b"null"),
            Some(b'-' | b'0'..=b'9') => self.scan_number(),
            Some(_) => Err(ContractError(format!("{}：非法 JSON 起始字符。", self.what))),
            None => Err(ContractError(format!("{}：JSON 意外结束。", self.what))),
        }
    }

    fn scan_object(&mut self, depth: usize) -> ContractResult<()> {
        if depth > MAX_JSON_DEPTH {
            return Err(ContractError(format!(
                "{}：JSON 嵌套超过最大深度 {}。",
                self.what, MAX_JSON_DEPTH
            )));
        }
        self.pos += 1; // '{'
        self.skip_ws();
        if self.peek() == Some(b'}') {
            self.pos += 1;
            return Ok(());
        }
        let mut keys = HashSet::<String>::new();
        loop {
            self.skip_ws();
            if self.peek() != Some(b'"') {
                return Err(ContractError(format!(
                    "{}：JSON 对象键必须是字符串（禁止尾随逗号）。",
                    self.what
                )));
            }
            let key = self.scan_string()?;
            if !keys.insert(key.clone()) {
                return Err(ContractError(format!(
                    "{}：存在重复属性“{}”。",
                    self.what, key
                )));
            }
            self.skip_ws();
            if self.peek() != Some(b':') {
                return Err(ContractError(format!("{}：JSON 对象缺少冒号。", self.what)));
            }
            self.pos += 1;
            self.scan_value(depth)?;
            self.skip_ws();
            match self.peek() {
                Some(b',') => {
                    self.pos += 1;
                }
                Some(b'}') => {
                    self.pos += 1;
                    return Ok(());
                }
                _ => {
                    return Err(ContractError(format!(
                        "{}：JSON 对象分隔符或结束符非法。",
                        self.what
                    )));
                }
            }
        }
    }

    fn scan_array(&mut self, depth: usize) -> ContractResult<()> {
        if depth > MAX_JSON_DEPTH {
            return Err(ContractError(format!(
                "{}：JSON 嵌套超过最大深度 {}。",
                self.what, MAX_JSON_DEPTH
            )));
        }
        self.pos += 1; // '['
        self.skip_ws();
        if self.peek() == Some(b']') {
            self.pos += 1;
            return Ok(());
        }
        loop {
            self.scan_value(depth)?;
            self.skip_ws();
            match self.peek() {
                Some(b',') => {
                    self.pos += 1;
                }
                Some(b']') => {
                    self.pos += 1;
                    return Ok(());
                }
                _ => {
                    return Err(ContractError(format!(
                        "{}：JSON 数组分隔符或结束符非法。",
                        self.what
                    )));
                }
            }
        }
    }

    fn scan_string(&mut self) -> ContractResult<String> {
        let start = self.pos;
        if self.peek() != Some(b'"') {
            return Err(ContractError(format!("{}：预期字符串起始引号。", self.what)));
        }
        self.pos += 1;
        while let Some(b) = self.peek() {
            match b {
                b'"' => {
                    self.pos += 1;
                    let slice = &self.input[start..self.pos];
                    return serde_json::from_slice::<String>(slice).map_err(|e| {
                        ContractError(format!("{}：字符串转义非法（{e}）。", self.what))
                    });
                }
                b'\\' => {
                    self.pos += 1;
                    match self.peek() {
                        Some(b'"' | b'\\' | b'/' | b'b' | b'f' | b'n' | b'r' | b't') => {
                            self.pos += 1;
                        }
                        Some(b'u') => {
                            self.pos += 1;
                            if self.pos + 4 > self.input.len()
                                || !self.input[self.pos..self.pos + 4]
                                    .iter()
                                    .all(|c| c.is_ascii_hexdigit())
                            {
                                return Err(ContractError(format!(
                                    "{}：无效的 \\uXXXX 转义。",
                                    self.what
                                )));
                            }
                            self.pos += 4;
                        }
                        _ => {
                            return Err(ContractError(format!(
                                "{}：非法字符串转义。",
                                self.what
                            )));
                        }
                    }
                }
                0x00..=0x1F => {
                    return Err(ContractError(format!(
                        "{}：字符串包含未转义控制字符。",
                        self.what
                    )));
                }
                _ => self.pos += 1,
            }
        }
        Err(ContractError(format!("{}：字符串未闭合。", self.what)))
    }

    fn scan_number(&mut self) -> ContractResult<()> {
        if self.peek() == Some(b'-') {
            self.pos += 1;
        }
        match self.peek() {
            Some(b'0') => {
                self.pos += 1;
            }
            Some(b'1'..=b'9') => {
                self.pos += 1;
                while matches!(self.peek(), Some(b'0'..=b'9')) {
                    self.pos += 1;
                }
            }
            _ => return Err(ContractError(format!("{}：非法数字。", self.what))),
        }
        if self.peek() == Some(b'.') {
            self.pos += 1;
            if !matches!(self.peek(), Some(b'0'..=b'9')) {
                return Err(ContractError(format!("{}：小数部分非法。", self.what)));
            }
            while matches!(self.peek(), Some(b'0'..=b'9')) {
                self.pos += 1;
            }
        }
        if matches!(self.peek(), Some(b'e' | b'E')) {
            self.pos += 1;
            if matches!(self.peek(), Some(b'+' | b'-')) {
                self.pos += 1;
            }
            if !matches!(self.peek(), Some(b'0'..=b'9')) {
                return Err(ContractError(format!("{}：指数部分非法。", self.what)));
            }
            while matches!(self.peek(), Some(b'0'..=b'9')) {
                self.pos += 1;
            }
        }
        Ok(())
    }

    fn expect_literal(&mut self, lit: &[u8]) -> ContractResult<()> {
        if self.input[self.pos..].starts_with(lit) {
            self.pos += lit.len();
            Ok(())
        } else {
            Err(ContractError(format!("{}：非法 JSON 字面量。", self.what)))
        }
    }
}

pub fn ensure_no_extra_keys(
    obj: &Map<String, Value>,
    allowed: &[&str],
    what: &str,
) -> ContractResult<()> {
    for key in obj.keys() {
        if !allowed.iter().any(|a| *a == key.as_str()) {
            return Err(ContractError(format!("{what}：存在未知字段“{key}”。")));
        }
    }
    Ok(())
}

pub fn get_str<'a>(obj: &'a Map<String, Value>, name: &str) -> Option<&'a str> {
    obj.get(name).and_then(Value::as_str)
}

pub fn require_non_empty_str<'a>(
    obj: &'a Map<String, Value>,
    name: &str,
    what: &str,
) -> ContractResult<&'a str> {
    match get_str(obj, name) {
        Some(s) if !s.is_empty() => Ok(s),
        _ => Err(ContractError(format!("{what}：缺少非空字符串字段“{name}”。"))),
    }
}

pub fn get_i32(obj: &Map<String, Value>, name: &str) -> Option<i32> {
    let v = obj.get(name)?.as_i64()?;
    i32::try_from(v).ok()
}

pub fn get_i64(obj: &Map<String, Value>, name: &str) -> Option<i64> {
    obj.get(name)?.as_i64()
}

pub fn get_bool(obj: &Map<String, Value>, name: &str) -> Option<bool> {
    obj.get(name)?.as_bool()
}

/// Validates exact GUID `"D"` format (`xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx`) and non-empty UUID.
pub fn parse_uuid_d(text: &str) -> Option<Uuid> {
    if text.len() != 36 {
        return None;
    }
    let bytes = text.as_bytes();
    if bytes[8] != b'-' || bytes[13] != b'-' || bytes[18] != b'-' || bytes[23] != b'-' {
        return None;
    }
    let uuid = Uuid::try_parse(text).ok()?;
    if uuid.is_nil() {
        return None;
    }
    Some(uuid)
}

pub fn is_nonce(text: &str) -> bool {
    if text.len() != 44 || !text.ends_with('=') {
        return false;
    }
    match base64::engine::general_purpose::STANDARD.decode(text) {
        Ok(decoded) => decoded.len() == 32,
        Err(_) => false,
    }
}

pub fn is_sha256(text: &str) -> bool {
    text.len() == 64 && text.bytes().all(|b| b.is_ascii_hexdigit())
}

pub fn is_three_part_version(text: &str) -> bool {
    if text.trim().is_empty() {
        return false;
    }
    let parts: Vec<&str> = text.split('.').collect();
    parts.len() == 3
        && parts
            .iter()
            .all(|p| !p.is_empty() && p.bytes().all(|b| b.is_ascii_digit()))
}

/// Matches .NET `Path.IsPathFullyQualified` on Windows:
/// - `X:\...` or `X:/...` where `X` is ASCII alphabetic
/// - `\\...` or `//...` (UNC / device path)
pub fn is_windows_fully_qualified_path(path: &str) -> bool {
    let bytes = path.as_bytes();
    if bytes.len() >= 3
        && bytes[0].is_ascii_alphabetic()
        && bytes[1] == b':'
        && (bytes[2] == b'\\' || bytes[2] == b'/')
    {
        return true;
    }
    if bytes.len() >= 2 && (bytes[0] == b'\\' || bytes[0] == b'/') && (bytes[1] == b'\\' || bytes[1] == b'/') {
        return true;
    }
    false
}
