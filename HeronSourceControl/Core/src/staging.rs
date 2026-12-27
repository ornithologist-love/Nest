//! Git 索引操作。列表和快捷键都按调用方传入的路径处理，避免把未显示的改动一起暂存。
use std::collections::HashSet;

use crate::error::{CoreError, Result};
use crate::{ChangeKind, FileChange, Repository};

impl FileChange {
    pub(crate) fn is_staged(&self) -> bool {
        self.conflict.is_none() && self.staged != ChangeKind::Unmodified
    }
}

#[derive(Clone, Copy)]
enum Action {
    Stage,
    Unstage,
    Restore,
}

fn stale() -> CoreError {
    CoreError::Io {
        detail: "Changes are out of date. Refresh the file and try again.".into(),
    }
}

#[uniffi::export]
impl Repository {
    pub fn stage_files(&self, paths: Vec<String>) -> std::result::Result<(), CoreError> {
        self.change_index(&paths, Action::Stage)
    }

    pub fn unstage_files(&self, paths: Vec<String>) -> std::result::Result<(), CoreError> {
        self.change_index(&paths, Action::Unstage)
    }

    /// 只还原工作区，保留同一文件已暂存的版本。
    pub fn discard_unstaged(&self, paths: Vec<String>) -> std::result::Result<(), CoreError> {
        self.change_index(&paths, Action::Restore)
    }

    /// 对于已跟踪的普通文本文件，以打开差异时的索引内容作为前提条件。
    /// 改动块可以来自任一侧，工作区始终保持原样。
    pub fn update_index_text(
        &self,
        path: String,
        expected: String,
        content: String,
        from_worktree: bool,
    ) -> std::result::Result<(), CoreError> {
        let listing = self
            .git
            .run(&self.root, ["ls-files", "--stage", "-z", "--", &path])?;
        let record = std::str::from_utf8(&listing.stdout).map_err(|_| stale())?;
        let (meta, name) = record
            .trim_end_matches('\0')
            .split_once('\t')
            .ok_or_else(stale)?;
        let mut fields = meta.split_whitespace();
        let mode = fields.next().ok_or_else(stale)?;
        let oid = fields.next().ok_or_else(stale)?;
        if name != path
            || !matches!(mode, "100644" | "100755")
            || fields.next() != Some("0")
            || content.contains('\0')
            || expected.contains('\0')
        {
            return Err(stale());
        }
        let prior = self.git.run(&self.root, ["cat-file", "blob", oid])?;
        if prior.stdout != expected.as_bytes() {
            return Err(stale());
        }
        let mut args = vec!["hash-object", "-w", "--stdin"];
        let attr_path = format!("--path={path}");
        if from_worktree {
            args.push(&attr_path);
        }
        let blob = self
            .git
            .run_with_input(&self.root, args, content.as_bytes())?;
        let new_id = String::from_utf8_lossy(&blob.stdout);
        let entry = format!("{mode},{},{path}", new_id.trim());
        self.git
            .run(&self.root, ["update-index", "--cacheinfo", &entry])?;
        Ok(())
    }
}

impl Repository {
    fn change_index(&self, paths: &[String], action: Action) -> Result<()> {
        if paths.is_empty() {
            return Ok(());
        }
        let mut pending: HashSet<_> = paths.iter().collect();
        let status = self.status()?;
        let mut selected = Vec::new();
        for change in &status.changes {
            if change.conflict.is_some() || !pending.contains(&change.path) {
                continue;
            }
            let kind = match action {
                Action::Unstage => change.staged,
                Action::Stage | Action::Restore => change.unstaged,
            };
            if matches!(kind, ChangeKind::Unmodified | ChangeKind::Ignored)
                || matches!(action, Action::Restore)
                    && (kind == ChangeKind::Untracked || change.is_submodule)
            {
                continue;
            }
            pending.remove(&change.path);
            selected.push(change.path.as_str());
            if kind == ChangeKind::Renamed
                && let Some(old) = &change.orig_path
            {
                selected.push(old);
            }
        }
        if !pending.is_empty() {
            return Err(stale());
        }
        // NUL 分隔的路径通过 stdin 传递，避免 Windows 命令行长度上限并保留特殊字符。
        let (command, flag) = match action {
            Action::Stage => ("add", "-A"),
            Action::Unstage => ("reset", "-q"),
            Action::Restore => ("restore", "--worktree"),
        };
        self.git.run_with_input(
            &self.root,
            [
                command,
                flag,
                "--pathspec-from-file=-",
                "--pathspec-file-nul",
            ],
            selected.join("\0").as_bytes(),
        )?;
        Ok(())
    }

    pub(crate) fn staged_diff(&self) -> Result<String> {
        let diff = self.git.run(
            &self.root,
            ["diff", "--cached", "--no-ext-diff", "--no-textconv", "--"],
        )?;
        Ok(String::from_utf8_lossy(&diff.stdout).into_owned())
    }
}
