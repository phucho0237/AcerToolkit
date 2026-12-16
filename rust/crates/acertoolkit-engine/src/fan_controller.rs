// The control logic follows OpenSense's FanControlService (https://github.com/archivesteak/opensense), GPL-3.0-or-later,
// as the C# Features/FanController.cs.
//! Drives the fans from the engine's control loop, one tick a second (C#'s `FanController`): the firmware's Auto and
//! Max, a fixed boost over Auto (Custom), or a boost that follows a curve (Curve, stepped every 3 s on the temperature
//! averaged over those seconds). What was sent is remembered and only changes go out, except that Custom is sent again
//! every 30 s and everything is sent again on [`FanController::reapply`] (after waking, a mode change, a plug-in).
//! Anti-throttle takes the fans to full speed as the CPU or GPU nears its throttling point; Quiet keeps them on Auto,
//! as NitroSense does; and without a CPU temperature for 3 ticks, boosting fans go back to Auto (the failsafe).
//!
//! The controller lives on the control loop with the device, so it takes the device and the settings with each call
//! instead of holding them as C# does.

use std::time::{Duration, Instant};

use acertoolkit_contract::hardware::OperatingMode;
use acertoolkit_contract::monitoring::SensorSnapshot;
use acertoolkit_contract::settings::{CurvePoint, FanMode, FanSettings};

use crate::hardware::acer_device::AcerDevice;
use crate::hardware::acer_protocol::{FanBehavior, FanChannel, FanId, nearest_fan_speed};
use crate::hardware::wmi::WmiResult;
use crate::log;

/// Degrees under the trigger the chip must fall to before anti-throttle lets go.
const ANTI_THROTTLE_HYSTERESIS: f64 = 6.0;

/// How often a curve's speed is worked out again (OpenSense's CurveInterval).
const CURVE_INTERVAL: Duration = Duration::from_secs(3);

/// Custom is sent again this often: the firmware drops it on its own at times (OpenSense's ReassertInterval).
const REASSERT_INTERVAL: Duration = Duration::from_secs(30);

/// Ticks in a row without a CPU temperature before boosting fans are handed back.
const FAILSAFE_AFTER_MISSES: u32 = 3;

/// A refused fan behaviour is sent again every tick; the refusal is logged at once, then at most this often while it
/// goes on, so a firmware that keeps refusing doesn't fill the log.
pub const REFUSAL_LOG_INTERVAL: Duration = Duration::from_secs(60);

const CHANNELS: [FanChannel; 2] = [FanChannel::CPU, FanChannel::GPU];

fn index(fan: FanId) -> usize {
    match fan {
        FanId::Cpu => 0,
        FanId::Gpu => 1,
    }
}

/// What a fan is to be given: a behaviour and, on Custom, a boost.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Target {
    behavior: FanBehavior,
    percent: Option<i32>,
}

impl Target {
    const AUTO: Target = Target {
        behavior: FanBehavior::Auto,
        percent: None,
    };

    fn describe(self) -> String {
        match self.percent {
            Some(p) => format!("{} {p} %", self.behavior.name()),
            None => self.behavior.name().to_owned(),
        }
    }
}

/// What a tick did.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Tick {
    /// Something was sent.
    pub sent: bool,
    /// The failsafe handed the fans back at this tick (C#'s `FailsafeTripped`).
    pub failsafe_tripped: bool,
}

/// `now - last >= interval`, where no `last` is long ago (C#'s `DateTime.MinValue`).
fn due(now: Instant, last: Option<Instant>, interval: Duration) -> bool {
    last.is_none_or(|last| now.saturating_duration_since(last) >= interval)
}

#[derive(Default)]
pub struct FanController {
    followers: [CurveFollower; 2],
    curve_temps: [Option<(f64, i32)>; 2],
    applied_percent: [Option<i32>; 2],
    applied_behavior: Option<[FanBehavior; 2]>,
    curve_mode: Option<FanMode>,
    last_curve_step: Option<Instant>,
    last_assert: Option<Instant>,
    reapply: bool,
    anti_throttle: bool,
    cpu_misses: u32,
    touched: bool,
    refusals: u32,
    last_refusal_log: Option<Instant>,
    quiet_lock: bool,
    failsafe: bool,
}

impl FanController {
    pub fn new() -> Self {
        FanController {
            reapply: true,
            ..Self::default()
        }
    }

    /// Anti-throttle is holding the fans at full speed now.
    pub fn anti_throttle_active(&self) -> bool {
        self.anti_throttle
    }

    /// Quiet is keeping the fans on Auto.
    pub fn quiet_lock(&self) -> bool {
        self.quiet_lock
    }

    /// The fans were handed back to Auto for want of a CPU temperature.
    pub fn failsafe(&self) -> bool {
        self.failsafe
    }

    /// The boost each fan was last given on Custom (Custom and Curve); `None` on Auto or Max.
    pub fn current_boost(&self, fan: FanId) -> Option<i32> {
        self.applied_percent[index(fan)]
    }

    /// Sends everything again at the next tick (a setting changed, the machine woke, the mode changed).
    pub fn reapply(&mut self) {
        self.reapply = true;
    }

    /// One control-loop tick, after the sensors were read. `mode` is the power mode in force: Quiet keeps the fans on
    /// Auto. Only access denied comes out as an error.
    pub fn tick(
        &mut self,
        device: &mut AcerDevice,
        settings: &FanSettings,
        snapshot: &SensorSnapshot,
        mode: Option<OperatingMode>,
        now: Instant,
    ) -> WmiResult<Tick> {
        let mut outcome = Tick::default();
        self.add_curve_temperature(FanId::Cpu, snapshot.cpu_temperature);
        self.add_curve_temperature(FanId::Gpu, snapshot.effective_gpu_temperature());

        let reapply = std::mem::take(&mut self.reapply);
        let mut effective = settings.mode;

        // Quiet (NitroSense) keeps the fans on Auto.
        self.quiet_lock = mode == Some(OperatingMode::Quiet) && effective != FanMode::Auto;
        if self.quiet_lock {
            effective = FanMode::Auto;
        }

        self.update_anti_throttle(
            settings,
            snapshot,
            mode == Some(OperatingMode::Quiet) || effective == FanMode::Max,
        );
        let boosting = matches!(effective, FanMode::Custom | FanMode::Curve) || self.anti_throttle;

        // Failsafe: boosting without a CPU temperature is flying blind.
        if boosting && snapshot.cpu_temperature.is_none() {
            self.cpu_misses += 1;
            if self.cpu_misses >= FAILSAFE_AFTER_MISSES && !self.failsafe {
                self.failsafe = true;
                log::write("Fans: no CPU temperature; handing them back to Auto");
                outcome.failsafe_tripped = true;
            }
        } else {
            self.cpu_misses = 0;
            self.failsafe = false;
        }
        if self.failsafe {
            effective = FanMode::Auto;
            self.anti_throttle = false;
        }

        // Curves step every CurveInterval, and at once when the mode changes.
        if Some(effective) != self.curve_mode {
            for follower in &mut self.followers {
                follower.reset();
            }
        }
        let curve_step = due(now, self.last_curve_step, CURVE_INTERVAL.mul_f64(0.9))
            || Some(effective) != self.curve_mode
            || reapply;
        let targets = CHANNELS.map(|fan| self.target(fan, effective, settings, snapshot, curve_step));
        if curve_step {
            self.curve_temps = [None; 2];
            self.last_curve_step = Some(now);
            self.curve_mode = Some(effective);
        }

        let behaviors = targets.map(|t| t.behavior);
        let assert =
            reapply || (due(now, self.last_assert, REASSERT_INTERVAL) && behaviors.contains(&FanBehavior::Custom));
        let behavior_due = assert || self.applied_behavior != Some(behaviors);
        if behavior_due {
            let settings: Vec<_> = CHANNELS.iter().zip(behaviors).map(|(f, b)| (*f, b)).collect();
            if device.set_fan_behavior(&settings)? {
                if self.refusals > 0 {
                    if self.refusals > 1 {
                        log::write(&format!(
                            "Fans: the firmware took the fan behaviour after refusing it {} times",
                            self.refusals
                        ));
                    }
                    self.refusals = 0;
                    self.last_refusal_log = None;
                }
                let changed = self.applied_behavior != Some(behaviors);
                self.applied_behavior = Some(behaviors);
                self.applied_percent = [None; 2];
                self.touched = true;
                outcome.sent = true;
                if changed {
                    log::write(&format!(
                        "Fans: CPU {}, GPU {}",
                        targets[0].describe(),
                        targets[1].describe()
                    ));
                }
            } else {
                self.refusals += 1;
                if due(now, self.last_refusal_log, REFUSAL_LOG_INTERVAL) {
                    self.last_refusal_log = Some(now);
                    log::write(&if self.refusals == 1 {
                        "Fans: the firmware refused the fan behaviour".to_owned()
                    } else {
                        format!(
                            "Fans: the firmware refused the fan behaviour ({} times in a row)",
                            self.refusals
                        )
                    });
                }
            }
        }
        outcome.sent |= self.apply_speeds(device, &targets, assert || behavior_due)?;
        if assert {
            self.last_assert = Some(now);
        }
        Ok(outcome)
    }

    fn add_curve_temperature(&mut self, fan: FanId, temperature: Option<f64>) {
        let Some(t) = temperature else { return };
        let sum = &mut self.curve_temps[index(fan)];
        *sum = Some(match *sum {
            Some((total, count)) => (total + t, count + 1),
            None => (t, 1),
        });
    }

    fn update_anti_throttle(&mut self, settings: &FanSettings, snapshot: &SensorSnapshot, off: bool) {
        let was = self.anti_throttle;
        if settings.anti_throttle && !off {
            let cpu = snapshot.cpu_temperature;
            let gpu = snapshot.effective_gpu_temperature();
            let cpu_limit = f64::from(settings.anti_throttle_cpu_temperature);
            let gpu_limit = f64::from(settings.anti_throttle_gpu_temperature);
            self.anti_throttle = if !self.anti_throttle {
                cpu.is_some_and(|c| c >= cpu_limit) || gpu.is_some_and(|g| g >= gpu_limit)
            } else {
                !cpu.is_none_or(|c| c < cpu_limit - ANTI_THROTTLE_HYSTERESIS)
                    || !gpu.is_none_or(|g| g < gpu_limit - ANTI_THROTTLE_HYSTERESIS)
            };
        } else {
            self.anti_throttle = false;
        }
        if self.anti_throttle != was {
            log::write(if self.anti_throttle {
                "Anti-throttle: fans to full speed"
            } else {
                "Anti-throttle: released"
            });
        }
    }

    /// Sends each fan on Custom its speed, when it changed or `force`.
    fn apply_speeds(&mut self, device: &mut AcerDevice, targets: &[Target; 2], force: bool) -> WmiResult<bool> {
        let mut sent = false;
        for (i, fan) in CHANNELS.iter().enumerate() {
            let Target {
                behavior: FanBehavior::Custom,
                percent: Some(pct),
            } = targets[i]
            else {
                self.applied_percent[i] = None;
                continue;
            };
            if !force && self.applied_percent[i] == Some(pct) {
                continue;
            }
            if device.set_fan_speed(*fan, pct)? {
                self.applied_percent[i] = Some(pct);
                sent = true;
            }
        }
        Ok(sent)
    }

    fn target(
        &mut self,
        fan: FanChannel,
        mode: FanMode,
        settings: &FanSettings,
        snapshot: &SensorSnapshot,
        curve_step: bool,
    ) -> Target {
        if mode == FanMode::Max || self.anti_throttle {
            return Target {
                behavior: FanBehavior::Max,
                percent: None,
            };
        }
        let percent = match mode {
            FanMode::Custom => {
                self.followers[index(fan.id)].reset();
                if fan.id == FanId::Cpu {
                    settings.cpu_boost
                } else {
                    settings.gpu_boost
                }
            }
            FanMode::Curve => {
                let curve = if fan.id == FanId::Cpu {
                    &settings.cpu_curve
                } else {
                    &settings.gpu_curve
                };
                self.follow_curve(fan, curve, snapshot, curve_step)
            }
            _ => return Target::AUTO,
        };

        // The firmware only boosts in tens: send the nearest one it does, not one it would round down.
        let percent = nearest_fan_speed(percent.clamp(0, 100));

        // A boost of 0 % is exactly Auto: leave the fan on the firmware's own behaviour then.
        if percent > 0 {
            Target {
                behavior: FanBehavior::Custom,
                percent: Some(percent),
            }
        } else {
            Target::AUTO
        }
    }

    fn follow_curve(&mut self, fan: FanChannel, curve: &[CurvePoint], snapshot: &SensorSnapshot, step: bool) -> i32 {
        let i = index(fan.id);
        if !step && let Some(held) = self.followers[i].current() {
            return held;
        }
        let temperature = match self.curve_temps[i] {
            Some((sum, count)) if count > 0 => Some(sum / f64::from(count)),
            _ if fan.id == FanId::Cpu => snapshot.cpu_temperature,
            _ => snapshot.effective_gpu_temperature(),
        };
        let follower = &mut self.followers[i];
        if let Some(t) = temperature {
            return follower.update(t, curve);
        }
        if fan.id == FanId::Gpu && snapshot.gpu_powered_on == Some(false) {
            // A sleeping GPU is cold: nothing to add.
            follower.reset();
            return 0;
        }
        follower.current().unwrap_or(100)
    }

    /// Hands the fans back to the firmware when the engine stops (OpenSense's RestoreOnExit), so nothing stays boosted
    /// without anything watching the temperature. The fan mode comes back at the next start.
    pub fn release(&mut self, device: &mut AcerDevice) -> WmiResult<()> {
        let boosted = self
            .applied_behavior
            .is_none_or(|b| b.iter().any(|b| *b != FanBehavior::Auto));
        if self.touched && boosted {
            device.set_fan_behavior(&[
                (FanChannel::CPU, FanBehavior::Auto),
                (FanChannel::GPU, FanBehavior::Auto),
            ])?;
            log::write("Fans: handed back to Auto");
        }
        self.anti_throttle = false;
        self.applied_behavior = None;
        self.applied_percent = [None; 2];
        Ok(())
    }
}

/// C#'s `Math.Round(double)`: halves to even.
fn round_even(value: f64) -> i32 {
    value.round_ties_even() as i32
}

/// The boost a curve gives at a temperature (C#'s `FanController.Interpolate`).
pub fn interpolate(curve: &[CurvePoint], temperature: f64) -> i32 {
    if curve.is_empty() {
        return 0;
    }
    let mut points = curve.to_vec();
    points.sort_by_key(|p| p.temperature);
    let (first, last) = (points[0], points[points.len() - 1]);
    if temperature <= f64::from(first.temperature) {
        return first.boost;
    }
    if temperature >= f64::from(last.temperature) {
        return last.boost;
    }
    for pair in points.windows(2) {
        let (a, b) = (pair[0], pair[1]);
        if temperature <= f64::from(b.temperature) {
            let f = (temperature - f64::from(a.temperature)) / f64::from((b.temperature - a.temperature).max(1));
            return round_even(f64::from(a.boost) + f * f64::from(b.boost - a.boost));
        }
    }
    last.boost
}

/// Turns a fan's curve-step temperatures into a steady boost (OpenSense's CurveFollower). It follows the higher of the
/// last two readings, so the fans speed up at once but only slow down when the next reading confirms the drop. Changes
/// under 2 % are not sent.
#[derive(Clone, Debug, Default)]
pub struct CurveFollower {
    previous: Option<f64>,
    current: Option<i32>,
}

impl CurveFollower {
    const MIN_CHANGE_PERCENT: i32 = 2;

    pub fn current(&self) -> Option<i32> {
        self.current
    }

    pub fn reset(&mut self) {
        self.previous = None;
        self.current = None;
    }

    pub fn update(&mut self, temperature: f64, curve: &[CurvePoint]) -> i32 {
        let effective = self.previous.map_or(temperature, |p| p.max(temperature));
        self.previous = Some(temperature);

        let mut target = interpolate(curve, effective).clamp(0, 100);
        if let Some(current) = self.current
            && (target - current).abs() < Self::MIN_CHANGE_PERCENT
            && !matches!(target, 0 | 100)
        {
            target = current;
        }
        self.current = Some(target);
        target
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::hardware::acer_protocol::{fan_behavior_input, fan_speed_input};
    use crate::hardware::fake::FakeTransport;
    use crate::log::testing;

    // --- CurveFollowerTests ----------------------------------------------------------------------------------------

    fn linear() -> Vec<CurvePoint> {
        vec![CurvePoint::new(0, 0), CurvePoint::new(100, 100)]
    }

    #[test]
    fn interpolate_follows_the_points() {
        let default = FanSettings::default_curve(); // 40 0, 50 0, 60 10, 70 30, 80 60, 90 100
        for (temperature, boost) in [(20.0, 0), (95.0, 100), (60.0, 10), (65.0, 20), (75.0, 45)] {
            assert_eq!(interpolate(&default, temperature), boost, "{temperature}");
        }
    }

    #[test]
    fn interpolate_sorts_the_points_and_takes_an_empty_curve_as_0() {
        assert_eq!(
            interpolate(&[CurvePoint::new(70, 30), CurvePoint::new(60, 10)], 65.0),
            20
        );
        assert_eq!(interpolate(&[], 65.0), 0);
    }

    #[test]
    fn interpolate_rounds_halves_to_even_as_csharp() {
        let curve = [CurvePoint::new(0, 0), CurvePoint::new(10, 5)];
        assert_eq!(interpolate(&curve, 1.0), 0); // 0.5
        assert_eq!(interpolate(&curve, 3.0), 2); // 1.5
        assert_eq!(interpolate(&curve, 5.0), 2); // 2.5
    }

    #[test]
    fn speeds_up_at_once_and_slows_down_when_the_next_reading_agrees() {
        let default = FanSettings::default_curve();
        let mut follower = CurveFollower::default();
        assert_eq!(follower.update(70.0, &default), 30);
        assert_eq!(follower.update(80.0, &default), 60);
        assert_eq!(follower.update(70.0, &default), 60); // the higher of 80 and 70
        assert_eq!(follower.update(70.0, &default), 30);
        assert_eq!(follower.current(), Some(30));
    }

    #[test]
    fn changes_under_2_percent_are_not_sent() {
        let mut follower = CurveFollower::default();
        assert_eq!(follower.update(50.0, &linear()), 50);
        assert_eq!(follower.update(51.0, &linear()), 50);
        assert_eq!(follower.update(52.0, &linear()), 52);
    }

    #[test]
    fn off_and_full_speed_are_always_sent() {
        let mut follower = CurveFollower::default();
        follower.update(99.0, &linear());
        assert_eq!(follower.update(100.0, &linear()), 100);

        follower.reset();
        follower.update(1.0, &linear());
        follower.update(0.0, &linear()); // still the higher of 1 and 0
        assert_eq!(follower.update(0.0, &linear()), 0);
    }

    #[test]
    fn reset_forgets_the_last_reading() {
        let default = FanSettings::default_curve();
        let mut follower = CurveFollower::default();
        follower.update(80.0, &default);
        follower.reset();
        assert_eq!(follower.current(), None);
        assert_eq!(follower.update(70.0, &default), 30);
    }

    // --- FanControllerTests ----------------------------------------------------------------------------------------

    struct Fixture {
        firmware: FakeTransport,
        device: AcerDevice,
        settings: FanSettings,
        fans: FanController,
        t0: Instant,
        tripped: u32,
    }

    fn temps(cpu: Option<f64>, gpu: Option<f64>) -> SensorSnapshot {
        SensorSnapshot {
            cpu_temperature: cpu,
            gpu_temperature: gpu,
            ..SensorSnapshot::default()
        }
    }

    fn behaviour(cpu: FanBehavior, gpu: FanBehavior) -> u64 {
        fan_behavior_input(&[(FanChannel::CPU, cpu), (FanChannel::GPU, gpu)])
    }

    impl Fixture {
        fn new() -> Self {
            testing::use_memory();
            let firmware = FakeTransport::new();
            Fixture {
                device: AcerDevice::new(Box::new(firmware.clone())).without_settling(),
                firmware,
                settings: FanSettings {
                    anti_throttle: false,
                    ..FanSettings::default()
                },
                fans: FanController::new(),
                t0: Instant::now(),
                tripped: 0,
            }
        }

        fn behaviours(&self) -> Vec<u64> {
            self.firmware.inputs("SetGamingFanBehavior")
        }

        fn speeds(&self) -> Vec<u64> {
            self.firmware.inputs("SetGamingFanSpeed")
        }

        fn tick_with(&mut self, seconds: u64, temps: SensorSnapshot, mode: Option<OperatingMode>) -> bool {
            let now = self.t0 + Duration::from_secs(seconds);
            let tick = self
                .fans
                .tick(&mut self.device, &self.settings, &temps, mode, now)
                .unwrap();
            self.tripped += u32::from(tick.failsafe_tripped);
            tick.sent
        }

        fn tick(&mut self, seconds: u64) -> bool {
            self.tick_with(seconds, temps(Some(60.0), Some(50.0)), Some(OperatingMode::Balanced))
        }

        fn tick_temps(&mut self, seconds: u64, cpu: Option<f64>) {
            self.tick_with(seconds, temps(cpu, Some(50.0)), Some(OperatingMode::Balanced));
        }
    }

    #[test]
    fn auto_is_sent_once() {
        let mut f = Fixture::new();
        assert!(f.tick(0));
        assert!(!f.tick(1));
        assert_eq!(f.behaviours(), vec![behaviour(FanBehavior::Auto, FanBehavior::Auto)]);
        assert!(f.speeds().is_empty());
    }

    #[test]
    fn custom_sends_the_nearest_step_and_sends_it_again_every_30_seconds() {
        let mut f = Fixture::new();
        f.settings.mode = FanMode::Custom;
        f.settings.cpu_boost = 43;
        f.settings.gpu_boost = 0; // 0 % is Auto

        f.tick(0);
        assert_eq!(f.behaviours(), vec![behaviour(FanBehavior::Custom, FanBehavior::Auto)]);
        assert_eq!(f.speeds(), vec![fan_speed_input(FanChannel::CPU, 40)]);
        assert_eq!(f.fans.current_boost(FanId::Cpu), Some(40));
        assert_eq!(f.fans.current_boost(FanId::Gpu), None);

        f.firmware.clear_calls();
        f.tick(1);
        f.tick(29);
        assert!(f.firmware.calls().is_empty());

        f.tick(31);
        assert_eq!(f.behaviours(), vec![behaviour(FanBehavior::Custom, FanBehavior::Auto)]);
        assert_eq!(f.speeds(), vec![fan_speed_input(FanChannel::CPU, 40)]);
    }

    #[test]
    fn a_boost_that_rounds_to_0_is_auto() {
        let mut f = Fixture::new();
        f.settings.mode = FanMode::Custom;
        f.settings.cpu_boost = 4;
        f.settings.gpu_boost = 4;

        f.tick(0);
        assert_eq!(f.behaviours(), vec![behaviour(FanBehavior::Auto, FanBehavior::Auto)]);
        assert!(f.speeds().is_empty());
    }

    #[test]
    fn curve_follows_the_temperature() {
        let mut f = Fixture::new();
        f.settings.mode = FanMode::Curve; // the default curve: 60 °C 10 %, 70 °C 30 %, 80 °C 60 %

        f.tick_with(0, temps(Some(70.0), Some(80.0)), Some(OperatingMode::Balanced));
        assert_eq!(
            f.behaviours(),
            vec![behaviour(FanBehavior::Custom, FanBehavior::Custom)]
        );
        assert_eq!(
            f.speeds(),
            vec![
                fan_speed_input(FanChannel::CPU, 30),
                fan_speed_input(FanChannel::GPU, 60)
            ]
        );
    }

    #[test]
    fn quiet_keeps_the_fans_on_auto() {
        let mut f = Fixture::new();
        f.settings.mode = FanMode::Custom;

        f.tick_with(0, temps(Some(60.0), Some(50.0)), Some(OperatingMode::Quiet));
        assert!(f.fans.quiet_lock());
        assert_eq!(f.behaviours(), vec![behaviour(FanBehavior::Auto, FanBehavior::Auto)]);
        assert!(f.speeds().is_empty());
    }

    #[test]
    fn failsafe_hands_boosted_fans_back_after_3_ticks_without_a_cpu_temperature() {
        let mut f = Fixture::new();
        f.settings.mode = FanMode::Custom;

        f.tick(0);
        f.tick_temps(1, None);
        f.tick_temps(2, None);
        assert!(!f.fans.failsafe());
        f.tick_temps(3, None);
        f.tick_temps(4, None);
        assert!(f.fans.failsafe());
        assert_eq!(f.tripped, 1);
        assert_eq!(
            f.behaviours().last(),
            Some(&behaviour(FanBehavior::Auto, FanBehavior::Auto))
        );

        f.tick_temps(5, Some(60.0));
        assert!(!f.fans.failsafe());
        assert_eq!(
            f.behaviours().last(),
            Some(&behaviour(FanBehavior::Custom, FanBehavior::Custom))
        );
    }

    #[test]
    fn anti_throttle_goes_to_max_near_the_limit_and_lets_go_6_degrees_under_it() {
        let mut f = Fixture::new();
        f.settings.anti_throttle = true; // CPU at 92 °C

        f.tick_temps(0, Some(92.0));
        assert!(f.fans.anti_throttle_active());
        assert_eq!(
            f.behaviours().last(),
            Some(&behaviour(FanBehavior::Max, FanBehavior::Max))
        );

        f.tick_temps(1, Some(87.0));
        assert!(f.fans.anti_throttle_active());

        f.tick_temps(2, Some(85.0));
        assert!(!f.fans.anti_throttle_active());
        assert_eq!(
            f.behaviours().last(),
            Some(&behaviour(FanBehavior::Auto, FanBehavior::Auto))
        );
    }

    #[test]
    fn reapply_sends_everything_again_at_the_next_tick() {
        let mut f = Fixture::new();
        f.settings.mode = FanMode::Custom;
        f.tick(0);
        f.firmware.clear_calls();

        f.fans.reapply();
        f.tick(1);
        assert_eq!(f.behaviours().len(), 1);
        assert_eq!(f.speeds().len(), 2);
    }

    #[test]
    fn release_hands_boosted_fans_back_to_auto() {
        let mut f = Fixture::new();
        f.settings.mode = FanMode::Custom;
        f.tick(0);
        f.firmware.clear_calls();

        f.fans.release(&mut f.device).unwrap();
        assert_eq!(f.behaviours(), vec![behaviour(FanBehavior::Auto, FanBehavior::Auto)]);
    }

    #[test]
    fn release_leaves_fans_it_never_set_alone() {
        let mut f = Fixture::new();
        f.fans.release(&mut f.device).unwrap();
        assert!(f.firmware.calls().is_empty());
    }

    #[test]
    fn a_refused_behaviour_is_sent_every_tick_but_logged_once_a_minute() {
        let mut f = Fixture::new();
        f.settings.mode = FanMode::Custom;
        f.firmware.refuse("SetGamingFanBehavior");

        for s in 0..=120 {
            f.tick(s);
        }
        assert_eq!(f.behaviours().len(), 121);
        let refused = testing::lines_here("the firmware refused the fan behaviour");
        assert_eq!(refused.len(), 3); // at 0, 60 and 120 s
        assert!(refused[2].ends_with("(121 times in a row)"));

        f.firmware.state().refused.clear();
        f.tick(121);
        assert_eq!(
            testing::lines_here("the firmware took the fan behaviour after refusing it 121 times").len(),
            1
        );
    }
}
