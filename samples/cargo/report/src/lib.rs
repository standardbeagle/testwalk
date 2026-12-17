//! report depends on calc, so a change to calc reaches its tests.
pub fn total(xs: &[i64]) -> i64 {
    xs.iter().fold(0, |t, x| calc::add(t, *x))
}
