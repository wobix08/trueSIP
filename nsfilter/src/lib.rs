//! C interface around DeepFilterNet3 with the model embedded. A panic never crosses into the caller.
use df::tract::{DfParams, DfTract, RuntimeParams};
use ndarray::{ArrayView2, ArrayViewMut2};
use std::panic::{catch_unwind, AssertUnwindSafe};

pub struct Dfn(DfTract);

#[no_mangle]
pub extern "C" fn dfn_create(atten_lim_db: f32) -> *mut Dfn {
    // -15.5 dB: below the model's range, so quiet syllables are never zeroed outright.
    catch_unwind(|| {
        let rp = RuntimeParams::default_with_ch(1).with_atten_lim(atten_lim_db).with_thresholds(
            -15.5, 30., 20.);
        match DfTract::new(DfParams::default(), &rp) {
            Ok(t) => Box::into_raw(Box::new(Dfn(t))),
            Err(_) => std::ptr::null_mut(),
        }
    })
    .unwrap_or(std::ptr::null_mut())
}

#[no_mangle]
pub unsafe extern "C" fn dfn_frame_length(st: *const Dfn) -> usize {
    st.as_ref().map(|s| s.0.hop_size).unwrap_or(0)
}

#[no_mangle]
pub unsafe extern "C" fn dfn_set_atten_lim(st: *mut Dfn, db: f32) {
    if let Some(s) = st.as_mut() {
        let _ = catch_unwind(AssertUnwindSafe(|| s.0.set_atten_lim(db)));
    }
}

/// Returns 1 on success; 0 if the frame could not be processed (output untouched).
#[no_mangle]
pub unsafe extern "C" fn dfn_process(st: *mut Dfn, input: *const f32, output: *mut f32) -> i32 {
    let s = match st.as_mut() {
        Some(s) => s,
        None => return 0,
    };
    catch_unwind(AssertUnwindSafe(|| {
        let n = s.0.hop_size;
        let i = ArrayView2::from_shape_ptr((1, n), input);
        let o = ArrayViewMut2::from_shape_ptr((1, n), output);
        s.0.process(i, o).is_ok() as i32
    }))
    .unwrap_or(0)
}

#[no_mangle]
pub unsafe extern "C" fn dfn_destroy(st: *mut Dfn) {
    if !st.is_null() {
        let _ = catch_unwind(AssertUnwindSafe(|| drop(Box::from_raw(st))));
    }
}
