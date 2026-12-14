use std::{
    os::windows::ffi::OsStrExt,
    path::Path,
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::{HWND, LPARAM},
    Storage::FileSystem::ReplaceFileW,
    UI::{
        Accessibility::{HCF_HIGHCONTRASTON, HIGHCONTRASTW},
        WindowsAndMessaging::*,
    },
};
pub fn replace(target: &Path, tmp: &Path, backup: &Path) -> std::io::Result<()> {
    let wide = |p: &Path| p.as_os_str().encode_wide().chain([0]).collect::<Vec<_>>();
    // The UTF-16 buffers live through this synchronous call.
    let ok = unsafe {
        ReplaceFileW(
            wide(target).as_ptr(),
            wide(tmp).as_ptr(),
            wide(backup).as_ptr(),
            0,
            null(),
            null(),
        )
    };
    if ok == 0 {
        Err(std::io::Error::last_os_error())
    } else {
        Ok(())
    }
}
pub fn contrast() -> bool {
    let mut hc = HIGHCONTRASTW {
        cbSize: size_of::<HIGHCONTRASTW>() as u32,
        ..Default::default()
    };
    unsafe {
        SystemParametersInfoW(
            SPI_GETHIGHCONTRAST,
            hc.cbSize,
            (&mut hc as *mut HIGHCONTRASTW).cast(),
            0,
        ) != 0
            && hc.dwFlags & HCF_HIGHCONTRASTON != 0
    }
}
pub fn work_area() -> Option<(i32, i32, u32, u32)> {
    let mut r = windows_sys::Win32::Foundation::RECT::default();
    // The query writes exactly one RECT in screen coordinates.
    let ok = unsafe { SystemParametersInfoW(SPI_GETWORKAREA, 0, (&raw mut r).cast(), 0) };
    (ok != 0).then(|| {
        (
            r.left,
            r.top,
            (r.right - r.left) as u32,
            (r.bottom - r.top) as u32,
        )
    })
}
struct Lookup {
    pid: u32,
    hwnd: HWND,
}
unsafe extern "system" fn find(hwnd: HWND, ctx: LPARAM) -> i32 {
    // EnumWindows calls this synchronously with our stack-local lookup.
    unsafe {
        let lookup = &mut *(ctx as *mut Lookup);
        let mut pid = 0;
        GetWindowThreadProcessId(hwnd, &mut pid);
        if pid == lookup.pid && IsWindowVisible(hwnd) != 0 && GetWindow(hwnd, GW_OWNER).is_null() {
            lookup.hwnd = hwnd;
            return 0;
        }
    }
    1
}
pub fn window(pid: u32, close: bool) -> bool {
    let mut lookup = Lookup {
        pid,
        hwnd: null_mut(),
    };
    unsafe {
        EnumWindows(Some(find), (&mut lookup as *mut Lookup) as LPARAM);
        let hwnd = lookup.hwnd;
        let mut current = 0;
        if hwnd.is_null() || GetWindowThreadProcessId(hwnd, &mut current) == 0 || current != pid {
            return false;
        }
        if close {
            return PostMessageW(hwnd, WM_CLOSE, 0, 0) != 0;
        }
        if IsIconic(hwnd) != 0 {
            ShowWindowAsync(hwnd, SW_RESTORE);
        }
        SetForegroundWindow(hwnd) != 0
    }
}
