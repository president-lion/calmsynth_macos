# The rolling ball's test misses on the Mac

`world::tests::rolling::a_ball_rolled_on_oak_is_heard_and_the_faster_the_louder` (dsp/src/world/tests/rolling.rs) fails on the Mac, and nothing else in `cargo test --workspace` does (8 December 2026, the first Mac build).

## What happens

The test asks that a steel ball rolled at 2 m/s be more than twice as loud, by its changes, as one rolled at 0.5 m/s. On Windows it is. On the Mac:

* Apple silicon: faster 0.01297, slower 0.00689, 1.88 times.
* Intel code under Rosetta: faster 0.01406, slower 0.00814, 1.73 times.

Each is the same on every run, so it is not chance from run to run. The rolling slowly being a hundred times over lying still holds on both.

## The cause, as far as is known

The figures differ between the two Macs and from Windows with the same code, so they come from the platform's mathematics library (exp, ln and the like, which Rust's f64 methods call), not from the port. The roughness the ball rolls over is drawn and shaped through them, and a measure over a second of it is sensitive enough that the ratio moves by a tenth or two.

## What is to be chosen

Either the threshold is lowered to what holds everywhere (1.5 would), or the roughness's draw is made to use the libm crate's functions, which are the same on every platform, so the figures are too.
