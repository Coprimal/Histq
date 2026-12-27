use super::{ExitStatus, GitCommand, Spawned};
use std::io::{self, PipeReader, PipeWriter, Read, Write};
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::os::windows::process::CommandExt;
use std::ptr::{null, null_mut};
use std::sync::{Mutex, OnceLock};
use std::thread::{self, JoinHandle};
use std::time::Duration;
use windows_sys::Wdk::System::Threading::{NtQueryInformationProcess, ProcessBasicInformation};
use windows_sys::Win32::Foundation::{FILETIME, HANDLE, INVALID_HANDLE_VALUE, WAIT_OBJECT_0};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::IO::CancelSynchronousIo;
use windows_sys::Win32::System::JobObjects::{
    AssignProcessToJobObject, CreateJobObjectW, JOB_OBJECT_LIMIT_BREAKAWAY_OK,
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JobObjectExtendedLimitInformation,
    SetInformationJobObject, TerminateJobObject,
};
use windows_sys::Win32::System::Threading::{
    CREATE_NO_WINDOW, CREATE_SUSPENDED, GetExitCodeProcess, GetProcessTimes, INFINITE, OpenProcess,
    PROCESS_BASIC_INFORMATION, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_TERMINATE,
    TerminateProcess, WaitForSingleObject,
};

/// The most snapshots one `kill_tree` takes. Two are enough unless a process starts another during the walk.
const MAX_WALKS: usize = 8;

// Resumes every thread of a process. `std` does not give out the main thread's handle that `ResumeThread` needs.
#[link(name = "ntdll", kind = "raw-dylib")]
unsafe extern "system" {
    fn NtResumeProcess(process: HANDLE) -> i32;
}

/// Git starts suspended and enters its own job only in `proceed`, after the host's hook: Windows refuses to put a
/// process that already has a job into a host job that holds other processes, while a new job can always nest in
/// the host's. As git cannot run before that, a child is outside the jobs only when it was started to leave them.
pub struct Process {
    pid: u32,
    handle: OwnedHandle,
    job: OnceLock<OwnedHandle>,
    /// What `kill_tree` found. Kept for its second call, which then also finds the late children of these.
    descendants: Mutex<Vec<Descendant>>,
}

impl Process {
    pub fn pid(&self) -> u32 {
        self.pid
    }

    pub fn proceed(&self) -> io::Result<()> {
        // SAFETY: both pointers may be null: default security, no name.
        let job = unsafe { CreateJobObjectW(null(), null()) };
        if job.is_null() {
            return Err(io::Error::last_os_error());
        }
        // SAFETY: a new handle that nothing else owns.
        let job = unsafe { OwnedHandle::from_raw_handle(job) };
        // SAFETY: an all-zero value is valid: no limits.
        let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = unsafe { std::mem::zeroed() };
        // A daemon that asks to leave the job may do so; without this it could not start at all.
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_BREAKAWAY_OK;
        // SAFETY: `limits` has the type of this information class and the given size.
        check(unsafe {
            SetInformationJobObject(
                job.as_raw_handle(),
                JobObjectExtendedLimitInformation,
                (&raw const limits).cast(),
                size_of_val(&limits) as u32,
            )
        })?;
        // SAFETY: both handles are open.
        let assigned = check(unsafe {
            AssignProcessToJobObject(job.as_raw_handle(), self.handle.as_raw_handle())
        });
        if let Err(error) = assigned {
            // A git that something ended or let run before the hook answered was still started. It has no job.
            // SAFETY: the handle is open.
            return match unsafe { WaitForSingleObject(self.handle.as_raw_handle(), 0) } {
                WAIT_OBJECT_0 => Ok(()),
                _ => Err(error),
            };
        }
        let _ = self.job.set(job);
        // SAFETY: the handle is open.
        if unsafe { NtResumeProcess(self.handle.as_raw_handle()) } < 0 {
            return Err(io::Error::other("the process could not be resumed"));
        }
        Ok(())
    }

    /// Ends what descends from git by parent links, then what is left in the job. The links come first, because a
    /// process that left the job (MSYS starts its children so) is lost once its parent is gone.
    pub fn kill_tree(&self) {
        let mut descendants = super::lock(&self.descendants);
        for walk in 0..MAX_WALKS {
            let known = descendants.len();
            self.find_descendants(&mut descendants);
            if walk > 0 && descendants.len() == known {
                break;
            }
            // Parents first, so that none can replace a child. The next walk finds what one started until now.
            terminate(&self.handle);
            for descendant in descendants.iter() {
                terminate(&descendant.handle);
            }
        }
        if let Some(job) = self.job.get() {
            // SAFETY: the handle is open.
            unsafe { TerminateJobObject(job.as_raw_handle(), 1) };
        }
    }

    /// Adds the descendants of git that are not in `found` yet, each one after its parent.
    fn find_descendants(&self, found: &mut Vec<Descendant>) {
        let Some(git_created) = creation_time(&self.handle) else {
            return;
        };
        let processes = pids_and_parents();
        let (mut parent, mut parent_created) = (self.pid, git_created);
        let mut next = 0;
        loop {
            for &(pid, parent_pid) in &processes {
                if parent_pid == parent
                    && !found.iter().any(|known| known.pid == pid)
                    && let Some(child) = Descendant::open(pid, parent, parent_created)
                {
                    found.push(child);
                }
            }
            let Some(descendant) = found.get(next) else {
                return;
            };
            (parent, parent_created) = (descendant.pid, descendant.created);
            next += 1;
        }
    }

    pub fn wait_for_exit(&self) {
        // SAFETY: the handle is open.
        unsafe { WaitForSingleObject(self.handle.as_raw_handle(), INFINITE) };
    }

    /// The exit code. The open handle keeps the pid from being reused until this value is dropped.
    pub fn release(&self) -> ExitStatus {
        self.wait_for_exit();
        let mut code = u32::MAX;
        // SAFETY: the handle is open and `code` is valid for the call.
        unsafe { GetExitCodeProcess(self.handle.as_raw_handle(), &raw mut code) };
        ExitStatus::Code(code.cast_signed())
    }
}

/// A process that git or another descendant started. The open handle keeps its pid from being reused.
struct Descendant {
    pid: u32,
    created: u64,
    handle: OwnedHandle,
}

impl Descendant {
    /// `None` unless `pid` is a child of `parent`, whose handle the caller holds. Checked on the opened process:
    /// since the snapshot its pid may have gone to another one, and `parent` may be the reused pid of an older one.
    /// The times are wall-clock times: a child started after the clock was set back looks older and is missed.
    fn open(pid: u32, parent: u32, parent_created: u64) -> Option<Self> {
        let access = PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_TERMINATE;
        // SAFETY: passes no memory.
        let handle = unsafe { OpenProcess(access, 0, pid) };
        if handle.is_null() {
            return None;
        }
        // SAFETY: a new handle that nothing else owns.
        let handle = unsafe { OwnedHandle::from_raw_handle(handle) };
        let created = creation_time(&handle)?;
        let is_child = parent_pid(&handle)? == parent as usize && created > parent_created;
        is_child.then_some(Self {
            pid,
            created,
            handle,
        })
    }
}

fn terminate(process: &OwnedHandle) {
    // SAFETY: the handle is open.
    unsafe { TerminateProcess(process.as_raw_handle(), 1) };
}

fn creation_time(process: &OwnedHandle) -> Option<u64> {
    let mut times = [FILETIME::default(); 4];
    let [created, exited, kernel, user] = &mut times;
    // SAFETY: the handle is open and the four places are valid for the call.
    check(unsafe { GetProcessTimes(process.as_raw_handle(), created, exited, kernel, user) })
        .ok()?;
    Some(u64::from(created.dwHighDateTime) << 32 | u64::from(created.dwLowDateTime))
}

fn parent_pid(process: &OwnedHandle) -> Option<usize> {
    let mut info = PROCESS_BASIC_INFORMATION::default();
    // SAFETY: the handle is open; `info` has the type of this information class and the given size.
    let status = unsafe {
        NtQueryInformationProcess(
            process.as_raw_handle(),
            ProcessBasicInformation,
            (&raw mut info).cast(),
            size_of_val(&info) as u32,
            null_mut(),
        )
    };
    (status >= 0).then_some(info.InheritedFromUniqueProcessId)
}

/// Every process with the pid of its parent, which may be long gone; empty when Windows gives no snapshot.
fn pids_and_parents() -> Vec<(u32, u32)> {
    let mut processes = Vec::new();
    // SAFETY: passes no memory.
    let snapshot = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snapshot == INVALID_HANDLE_VALUE {
        return processes;
    }
    // SAFETY: a new handle that nothing else owns.
    let snapshot = unsafe { OwnedHandle::from_raw_handle(snapshot) };
    let mut entry = PROCESSENTRY32W {
        dwSize: size_of::<PROCESSENTRY32W>() as u32,
        ..Default::default()
    };
    // SAFETY: the snapshot is open, and `entry` is valid and has its size set.
    let mut more = unsafe { Process32FirstW(snapshot.as_raw_handle(), &raw mut entry) };
    while more != 0 {
        processes.push((entry.th32ProcessID, entry.th32ParentProcessID));
        // SAFETY: as above.
        more = unsafe { Process32NextW(snapshot.as_raw_handle(), &raw mut entry) };
    }
    processes
}

fn check(result: i32) -> io::Result<()> {
    if result == 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}

/// Nothing to prepare: `end_pipe_threads` cancels what the threads wait for.
pub struct Pipes;

impl Pipes {
    pub fn new() -> Self {
        Self
    }

    pub fn open(&mut self) -> io::Result<()> {
        Ok(())
    }

    pub fn reader(&self, pipe: PipeReader) -> Reader {
        Reader(pipe)
    }

    pub fn writer(&self, pipe: PipeWriter) -> io::Result<Writer> {
        Ok(Writer(pipe))
    }
}

pub fn end_pipe_threads(_: &mut Pipes, threads: impl Iterator<Item = JoinHandle<()>>) {
    for thread in threads {
        // Again until it ended: a thread between two reads has nothing to cancel yet.
        while !thread.is_finished() {
            // SAFETY: the thread's handle is open until `join`.
            unsafe { CancelSynchronousIo(thread.as_raw_handle()) };
            thread::sleep(Duration::from_millis(1));
        }
        let _ = thread.join();
    }
}

pub struct Reader(PipeReader);

impl Reader {
    pub fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        self.0.read(buffer)
    }
}

pub struct Writer(PipeWriter);

impl Writer {
    /// Writes everything and closes the pipe.
    pub fn write_all(mut self, bytes: &[u8]) -> io::Result<()> {
        self.0.write_all(bytes)
    }
}

pub fn spawn(command: &GitCommand) -> io::Result<Spawned> {
    super::std_spawn(
        command,
        |std| {
            std.creation_flags(CREATE_NO_WINDOW | CREATE_SUSPENDED);
        },
        |child| Process {
            pid: child.id(),
            handle: child.into(),
            job: OnceLock::new(),
            descendants: Mutex::default(),
        },
    )
}
