using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using OpenRA;
using OpenRA.Activities;
using OpenRA.Effects;
using OpenRA.GameRules;
using OpenRA.Graphics;
using OpenRA.Mods.Common;
using OpenRA.Mods.Common.Activities;
using OpenRA.Mods.Common.Effects;
using OpenRA.Mods.Common.Graphics;
using OpenRA.Mods.Common.Orders;
using OpenRA.Mods.Common.Traits;
using OpenRA.Mods.Common.Warheads;
using OpenRA.Mods.Common.Widgets;
using OpenRA.Primitives;
using OpenRA.Traits;
using OpenRA.Widgets;

namespace OpenRA.Mods.Ratc.Traits
{
	// =========================================================================
	// 1. ChronoResourceDelivery: Auto-teleports Ore Truck back to Ore Refinery
	// =========================================================================
	[Desc("When returning to a refinery to deliver resources, this harvester automatically teleports to the refinery dock.")]
	public class ChronoResourceDeliveryInfo : ConditionalTraitInfo, Requires<HarvesterInfo>
	{
		[Desc("Ticks between checking if the refinery dock cell is free for teleport.")]
		public readonly int CheckTeleportDelay = 10;

		[Desc("Sound played when warping out and in.")]
		public readonly string WarpSound = "chrotnk1.aud";

		[Desc("Optional sprite image for warp effect.")]
		public readonly string WarpImage = null;

		[Desc("Optional sprite sequence for warp effect.")]
		public readonly string WarpSequence = null;

		[Desc("Palette for warp sprite effect.")]
		public readonly string Palette = "effect";

		public override object Create(ActorInitializer init) { return new ChronoResourceDelivery(init.Self, this); }
	}

	public class ChronoResourceDelivery : ConditionalTrait<ChronoResourceDeliveryInfo>, INotifyHarvesterAction, ITick
	{
		Actor destRefinery;
		CPos? destination;
		CPos harvestedField;
		int ticksTillCheck;

		public ChronoResourceDelivery(Actor self, ChronoResourceDeliveryInfo info)
			: base(info) { }

		void ITick.Tick(Actor self)
		{
			if (IsTraitDisabled || destination == null)
				return;

			if (destRefinery == null || !destRefinery.IsInWorld || destRefinery.IsDead)
			{
				Reset();
				return;
			}

			if (ticksTillCheck <= 0)
			{
				ticksTillCheck = Info.CheckTeleportDelay;
				TeleportIfPossible(self);
			}
			else
				ticksTillCheck--;
		}

		public void MovingToResources(Actor self, CPos targetCell)
		{
			Reset();
		}

		public void MovingToRefinery(Actor self, Actor refineryActor)
		{
			var accept = refineryActor.TraitOrDefault<IAcceptResources>();
			if (accept == null)
				return;

			var deliveryCell = refineryActor.World.Map.CellContaining(accept.DeliveryPosition);
			if (destination != null && destination.Value != deliveryCell)
				ticksTillCheck = 0;

			harvestedField = self.World.Map.CellContaining(self.CenterPosition);
			destination = deliveryCell;
			destRefinery = refineryActor;
		}

		public void MovementCancelled(Actor self)
		{
			Reset();
		}

		public void Harvested(Actor self, string resourceType) { }

		void TeleportIfPossible(Actor self)
		{
			if (self.Location == destination.Value)
			{
				Reset();
				return;
			}

			// Don't bother teleporting if already right next to the refinery (<= 2 cells away)
			if ((self.Location - destination.Value).LengthSquared <= 4)
			{
				Reset();
				return;
			}

			var pos = self.Trait<IPositionable>();
			if (pos.CanEnterCell(destination.Value))
			{
				var targetCell = destination.Value;
				var refinery = destRefinery;
				var field = harvestedField;
				Reset();
				self.QueueActivity(false, new ChronoResourceTeleport(targetCell, Info, field, refinery));
			}
		}

		void Reset()
		{
			destination = null;
			destRefinery = null;
			ticksTillCheck = 0;
		}
	}

	public class ChronoResourceTeleport : Activity
	{
		readonly Actor refinery;
		readonly CPos destination;
		readonly ChronoResourceDeliveryInfo info;
		readonly CPos harvestedField;
		readonly WAngle dockAngle;

		public ChronoResourceTeleport(CPos destination, ChronoResourceDeliveryInfo info, CPos harvestedField, Actor refinery)
		{
			this.destination = destination;
			this.info = info;
			this.harvestedField = harvestedField;
			this.refinery = refinery;

			var refInfo = refinery.Info.TraitInfoOrDefault<RefineryInfo>();
			if (refInfo != null)
				dockAngle = refInfo.DockAngle;
		}

		public override bool Tick(Actor self)
		{
			if (refinery == null || !refinery.IsInWorld || refinery.IsDead)
				return true;

			var pos = self.Trait<IPositionable>();
			if (!pos.CanEnterCell(destination))
				return true;

			var srcPos = self.CenterPosition;
			if (!string.IsNullOrEmpty(info.WarpImage) && !string.IsNullOrEmpty(info.WarpSequence))
				self.World.AddFrameEndTask(w => w.Add(new SpriteEffect(srcPos, w, info.WarpImage, info.WarpSequence, info.Palette)));

			if (!string.IsNullOrEmpty(info.WarpSound))
				Game.Sound.Play(SoundType.World, info.WarpSound, srcPos);

			pos.SetPosition(self, destination);
			self.Generation++;

			var facing = self.TraitOrDefault<IFacing>();
			if (facing != null)
				facing.Facing = dockAngle;

			var dstPos = self.CenterPosition;
			if (!string.IsNullOrEmpty(info.WarpImage) && !string.IsNullOrEmpty(info.WarpSequence))
				self.World.AddFrameEndTask(w => w.Add(new SpriteEffect(dstPos, w, info.WarpImage, info.WarpSequence, info.Palette)));

			if (!string.IsNullOrEmpty(info.WarpSound))
				Game.Sound.Play(SoundType.World, info.WarpSound, dstPos);

			self.QueueActivity(new DeliverResources(self, refinery));
			self.QueueActivity(new FindAndDeliverResources(self, harvestedField));
			return true;
		}
	}

	// =========================================================================
	// 2. DroneCarrierMaster & DroneCarrierSlave: Launches 3 drones that return & reload
	// =========================================================================
	[Desc("Launches autonomous attack drones that engage targets and return to this carrier to reload.")]
	public class DroneCarrierMasterInfo : ConditionalTraitInfo
	{
		[ActorReference]
		[FieldLoader.Require]
		[Desc("Drone actor types hosted by this carrier (list once per slot, e.g. 3 entries for 3 drones).")]
		public readonly string[] Actors = Array.Empty<string>();

		[Desc("Armament names on this carrier that trigger drone launches.")]
		public readonly HashSet<string> ArmamentNames = new() { "primary" };

		[Desc("Ticks required to reload a drone after it docks back into the carrier.")]
		public readonly int RearmTicks = 50;

		[Desc("Ticks required to rebuild a destroyed drone.")]
		public readonly int RespawnTicks = 225;

		[Desc("Maximum distance a drone may fly from the carrier before being recalled.")]
		public readonly WDist MaxSlaveDistance = WDist.FromCells(20);

		[Desc("Vertical launch offset above the carrier.")]
		public readonly WVec LaunchOffset = new(0, 0, 512);

		[Desc("Optional sound played when launching a drone.")]
		public readonly string LaunchSound = null;

		public override object Create(ActorInitializer init) { return new DroneCarrierMaster(init.Self, this); }
	}

	public class DroneCarrierMaster : ConditionalTrait<DroneCarrierMasterInfo>, ITick, INotifyAttack, INotifyKilled, INotifyActorDisposing, IResolveOrder, ISelectionBar
	{
		public class DroneSlot
		{
			public string ActorName;
			public Actor Actor;
			public DroneCarrierSlave Slave;
			public bool IsLaunched;
			public int RearmTicks;
			public bool IsValid => Actor != null && !Actor.IsDead && !Actor.Disposed;
		}

		readonly DroneSlot[] slots;
		int respawnTicks;
		int distanceCheckTicks;

		public DroneCarrierMaster(Actor self, DroneCarrierMasterInfo info)
			: base(info)
		{
			slots = new DroneSlot[info.Actors.Length];
			for (var i = 0; i < info.Actors.Length; i++)
				slots[i] = new DroneSlot { ActorName = info.Actors[i] };
		}

		protected override void Created(Actor self)
		{
			base.Created(self);
			for (var i = 0; i < slots.Length; i++)
				SpawnDockedDrone(self, slots[i]);
		}

		void SpawnDockedDrone(Actor self, DroneSlot slot)
		{
			self.World.AddFrameEndTask(w =>
			{
				if (self.IsDead || self.Disposed)
					return;

				var drone = w.CreateActor(false, slot.ActorName.ToLowerInvariant(), new TypeDictionary
				{
					new OwnerInit(self.Owner),
					new FactionInit(self.Owner.Faction.InternalName),
					new LocationInit(self.Location),
					new CenterPositionInit(self.CenterPosition + Info.LaunchOffset)
				});

				var slave = drone.Trait<DroneCarrierSlave>();
				slave.LinkMaster(self, this, slot);
				slot.Actor = drone;
				slot.Slave = slave;
				slot.IsLaunched = false;
				slot.RearmTicks = 0;
			});
		}

		void INotifyAttack.PreparingAttack(Actor self, in Target target, Armament a, Barrel barrel) { }

		void INotifyAttack.Attacking(Actor self, in Target target, Armament a, Barrel barrel)
		{
			if (IsTraitDisabled || !Info.ArmamentNames.Contains(a.Info.Name))
				return;

			// Retarget any airborne drones that still have ammo
			foreach (var s in slots)
			{
				if (s.IsLaunched && s.IsValid && s.Slave.HasAmmo)
					s.Slave.OrderAttack(s.Actor, target);
			}

			// Launch one ready docked drone per weapon trigger
			var ready = slots.FirstOrDefault(s => !s.IsLaunched && s.RearmTicks <= 0 && s.IsValid);
			if (ready == null)
				return;

			LaunchDrone(self, ready, target);
		}

		void LaunchDrone(Actor self, DroneSlot slot, Target target)
		{
			slot.IsLaunched = true;
			var drone = slot.Actor;
			var launchPos = self.CenterPosition + Info.LaunchOffset;
			var facing = self.TraitOrDefault<IFacing>()?.Facing ?? WAngle.Zero;

			if (!string.IsNullOrEmpty(Info.LaunchSound))
				Game.Sound.Play(SoundType.World, Info.LaunchSound, launchPos);

			self.World.AddFrameEndTask(w =>
			{
				if (self.IsDead || self.Disposed || drone == null || drone.IsDead || drone.Disposed)
				{
					slot.IsLaunched = false;
					return;
				}

				if (!drone.IsInWorld)
				{
					drone.Trait<IPositionable>().SetCenterPosition(drone, launchPos);
					var df = drone.TraitOrDefault<IFacing>();
					if (df != null)
						df.Facing = facing;

					w.Add(drone);
				}

				slot.Slave.OrderAttack(drone, target);
			});
		}

		public void OnDroneDocked(Actor self, DroneSlot slot)
		{
			slot.IsLaunched = false;
			slot.RearmTicks = Info.RearmTicks;
		}

		public void RecallAll()
		{
			foreach (var s in slots)
				if (s.IsLaunched && s.IsValid)
					s.Slave.ReturnToCarrier(s.Actor);
		}

		void IResolveOrder.ResolveOrder(Actor self, Order order)
		{
			if (order.OrderString == "Stop")
				RecallAll();
		}

		void ITick.Tick(Actor self)
		{
			if (!self.IsInWorld || self.IsDead)
				return;

			var hasDeadSlot = false;
			foreach (var s in slots)
			{
				if (!s.IsValid)
				{
					s.IsLaunched = false;
					hasDeadSlot = true;
				}
				else if (!s.IsLaunched && s.RearmTicks > 0)
				{
					s.RearmTicks--;
				}
			}

			if (hasDeadSlot)
			{
				if (respawnTicks <= 0)
					respawnTicks = Info.RespawnTicks;
				else if (--respawnTicks <= 0)
				{
					var dead = slots.FirstOrDefault(s => !s.IsValid);
					if (dead != null)
						SpawnDockedDrone(self, dead);
				}
			}
			else
				respawnTicks = 0;

			if (--distanceCheckTicks <= 0)
			{
				distanceCheckTicks = 30;
				var maxSq = (long)Info.MaxSlaveDistance.Length * Info.MaxSlaveDistance.Length;
				foreach (var s in slots)
				{
					if (s.IsLaunched && s.IsValid)
					{
						var distSq = (s.Actor.CenterPosition - self.CenterPosition).HorizontalLengthSquared;
						if (distSq > maxSq)
							s.Slave.ReturnToCarrier(s.Actor);
					}
				}
			}
		}

		void CleanupDrones(Actor self)
		{
			foreach (var s in slots)
			{
				var drone = s.Actor;
				s.Actor = null;
				s.IsLaunched = false;
				if (drone == null || drone.IsDead || drone.Disposed)
					continue;

				self.World.AddFrameEndTask(w =>
				{
					if (drone.Disposed)
						return;

					if (drone.IsInWorld)
						drone.Kill(self);
					else
						drone.Dispose();
				});
			}
		}

		void INotifyKilled.Killed(Actor self, AttackInfo e) { CleanupDrones(self); }
		void INotifyActorDisposing.Disposing(Actor self) { CleanupDrones(self); }

		float ISelectionBar.GetValue()
		{
			if (slots.Length == 0)
				return 0f;
			var readyCount = slots.Count(s => s.IsValid && !s.IsLaunched && s.RearmTicks <= 0);
			return (float)readyCount / slots.Length;
		}

		Color ISelectionBar.GetColor() { return Color.Cyan; }
		bool ISelectionBar.DisplayWhenEmpty => true;
	}

	[Desc("Autonomous attack drone slaved to a DroneCarrierMaster.")]
	public class DroneCarrierSlaveInfo : ConditionalTraitInfo
	{
		public override object Create(ActorInitializer init) { return new DroneCarrierSlave(init.Self, this); }
	}

	public class DroneCarrierSlave : ConditionalTrait<DroneCarrierSlaveInfo>, ITick, INotifyIdle
	{
		readonly AmmoPool[] ammoPools;
		Actor master;
		DroneCarrierMaster carrier;
		DroneCarrierMaster.DroneSlot slot;

		public DroneCarrierSlave(Actor self, DroneCarrierSlaveInfo info)
			: base(info)
		{
			ammoPools = self.TraitsImplementing<AmmoPool>().ToArray();
		}

		public bool HasAmmo => ammoPools.Length == 0 || ammoPools.Any(p => p.HasAmmo);

		public void LinkMaster(Actor masterActor, DroneCarrierMaster carrierMaster, DroneCarrierMaster.DroneSlot slotEntry)
		{
			master = masterActor;
			carrier = carrierMaster;
			slot = slotEntry;
		}

		public void OrderAttack(Actor self, in Target target)
		{
			if (self.IsDead || !self.IsInWorld || !HasAmmo)
				return;

			var atk = self.TraitOrDefault<AttackBase>();
			if (atk != null)
				atk.AttackTarget(target, AttackSource.Default, false, true);
		}

		public void ReturnToCarrier(Actor self)
		{
			if (self.IsDead || !self.IsInWorld)
				return;

			if (master == null || master.IsDead || !master.IsInWorld)
			{
				self.World.AddFrameEndTask(w => { if (!self.IsDead) self.Kill(self); });
				return;
			}

			if (self.CurrentActivity is ReturnToDroneCarrier)
				return;

			self.QueueActivity(false, new ReturnToDroneCarrier(self, master, carrier, slot, ammoPools));
		}

		void ITick.Tick(Actor self)
		{
			if (!self.IsInWorld || self.IsDead)
				return;

			if (master == null || master.IsDead || !master.IsInWorld)
			{
				self.World.AddFrameEndTask(w => { if (!self.IsDead) self.Kill(self); });
				return;
			}

			if (!HasAmmo && !(self.CurrentActivity is ReturnToDroneCarrier))
				ReturnToCarrier(self);
		}

		void INotifyIdle.TickIdle(Actor self)
		{
			ReturnToCarrier(self);
		}
	}

	public class ReturnToDroneCarrier : Activity
	{
		readonly Actor master;
		readonly DroneCarrierMaster carrier;
		readonly DroneCarrierMaster.DroneSlot slot;
		readonly AmmoPool[] ammoPools;

		public ReturnToDroneCarrier(Actor self, Actor master, DroneCarrierMaster carrier, DroneCarrierMaster.DroneSlot slot, AmmoPool[] ammoPools)
		{
			this.master = master;
			this.carrier = carrier;
			this.slot = slot;
			this.ammoPools = ammoPools;
		}

		public override bool Tick(Actor self)
		{
			if (IsCanceling || self.IsDead)
				return true;

			if (master == null || master.IsDead || !master.IsInWorld)
			{
				self.World.AddFrameEndTask(w => { if (!self.IsDead) self.Kill(self); });
				return true;
			}

			var distSq = (self.CenterPosition - master.CenterPosition).HorizontalLengthSquared;
			if (distSq <= 1024L * 1024L)
			{
				self.World.AddFrameEndTask(w =>
				{
					if (self.IsDead || self.Disposed || master.IsDead || master.Disposed)
						return;

					var health = self.TraitOrDefault<Health>();
					if (health != null)
						self.InflictDamage(self, new Damage(-health.MaxHP));

					foreach (var pool in ammoPools)
						while (pool.GiveAmmo(self, 1)) { }

					var aircraft = self.TraitOrDefault<Aircraft>();
					if (aircraft != null)
						aircraft.RemoveInfluence();

					if (self.IsInWorld)
						w.Remove(self);

					carrier.OnDroneDocked(master, slot);
				});

				return true;
			}

			if (ChildActivity == null)
				QueueChild(new Fly(self, Target.FromActor(master), new WDist(768)));

			TickChild(self);
			return false;
		}
	}

	// =========================================================================
	// 3. CryoFrozen: Completely freezes movement AND weapon fire while active,
	//    and deals steady ticking frostbite damage while frozen!
	// =========================================================================
	[Desc("Completely immobilizes, prevents weapon firing, and deals ticking frostbite damage while enabled (used by Canadian Cryo weapons).")]
	public class CryoFrozenInfo : ConditionalTraitInfo
	{
		[Desc("Frostbite damage applied every TickInterval ticks while frozen.")]
		public readonly int TickDamage = 280;

		[Desc("Ticks between frostbite damage ticks while frozen (25 ticks = 1 second).")]
		public readonly int TickInterval = 12;

		[Desc("Incoming damage percentage multiplier while frozen (125 = +25% more susceptible to damage).")]
		public readonly int DamageModifier = 125;

		[Desc("Damage types used for frostbite damage.")]
		public readonly BitSet<DamageType> DamageTypes = default;

		public override object Create(ActorInitializer init) { return new CryoFrozen(this); }
	}

	public class CryoFrozen : ConditionalTrait<CryoFrozenInfo>, ISpeedModifier, IReloadModifier, IFirepowerModifier, IDamageModifier, ITick, ISync
	{
		Actor selfActor;
		bool wasFrozen;
		[Sync]
		int frostTicks;
		[Sync]
		int thawedUntilTick;
		AttackBase[] attackBases;

		public CryoFrozen(CryoFrozenInfo info)
			: base(info) { }

		public void ForceThaw(World world, int durationTicks = 1200)
		{
			thawedUntilTick = world.WorldTick + durationTicks;
			if (selfActor != null)
				selfActor.Owner?.PlayerActor?.TraitOrDefault<PowerManager>()?.UpdateActor(selfActor);
		}

		bool IsEffectivelyFrozen => !IsTraitDisabled && (selfActor == null || selfActor.World.WorldTick >= thawedUntilTick);

		protected override void Created(Actor self)
		{
			base.Created(self);
			selfActor = self;
			attackBases = self.TraitsImplementing<AttackBase>().ToArray();
		}

		protected override void TraitEnabled(Actor self)
		{
			base.TraitEnabled(self);
			frostTicks = 0;
			if (!IsEffectivelyFrozen)
				return;
			self.CancelActivity();
			if (attackBases != null)
				foreach (var ab in attackBases)
					ab.OnStopOrder(self);
			self.Owner?.PlayerActor?.TraitOrDefault<PowerManager>()?.UpdateActor(self);
		}

		protected override void TraitDisabled(Actor self)
		{
			base.TraitDisabled(self);
			self.Owner?.PlayerActor?.TraitOrDefault<PowerManager>()?.UpdateActor(self);
		}

		int ISpeedModifier.GetSpeedModifier() { return IsEffectivelyFrozen ? 0 : 100; }

		int IReloadModifier.GetReloadModifier() { return IsEffectivelyFrozen ? 10000 : 100; }

		int IFirepowerModifier.GetFirepowerModifier() { return IsEffectivelyFrozen ? 0 : 100; }

		int IDamageModifier.GetDamageModifier(Actor attacker, Damage damage)
		{
			if (!IsEffectivelyFrozen || damage.Value <= 0 || attacker == selfActor)
				return 100;

			return Info.DamageModifier;
		}

		void ITick.Tick(Actor self)
		{
			var frozen = IsEffectivelyFrozen;
			if (frozen)
			{
				if (!wasFrozen || self.CurrentActivity != null)
					self.CancelActivity();

				if (attackBases != null)
					foreach (var ab in attackBases)
						ab.OnStopOrder(self);

				if (Info.TickDamage > 0 && Info.TickInterval > 0 && self.IsInWorld && !self.IsDead)
				{
					frostTicks++;
					if (frostTicks >= Info.TickInterval)
					{
						frostTicks = 0;
						self.InflictDamage(self, new Damage(Info.TickDamage, Info.DamageTypes));
					}
				}
			}
			else
				frostTicks = 0;

			wasFrozen = frozen;
		}
	}

	// =========================================================================
	// 3b. ReturnToBaseWhenOutOfAmmo: Ensures all rearmable air units return home
	// =========================================================================
	[Desc("Automatically orders any rearmable aircraft to return to base whenever all its AmmoPools are empty.")]
	public class ReturnToBaseWhenOutOfAmmoInfo : TraitInfo
	{
		public override object Create(ActorInitializer init) { return new ReturnToBaseWhenOutOfAmmo(init.Self); }
	}

	public class ReturnToBaseWhenOutOfAmmo : ITick
	{
		readonly AmmoPool[] ammoPools;
		readonly Rearmable rearmable;
		readonly Aircraft aircraft;
		int checkTicks;

		public ReturnToBaseWhenOutOfAmmo(Actor self)
		{
			ammoPools = self.TraitsImplementing<AmmoPool>().ToArray();
			rearmable = self.TraitOrDefault<Rearmable>();
			aircraft = self.TraitOrDefault<Aircraft>();
		}

		void ITick.Tick(Actor self)
		{
			if (rearmable == null || aircraft == null || ammoPools.Length == 0)
				return;

			if (!self.IsInWorld || self.IsDead)
				return;

			if (++checkTicks < 5)
				return;
			checkTicks = 0;

			// Only trigger when ALL ammo pools are completely empty
			if (ammoPools.Any(p => p.HasAmmo))
				return;

			// Already returning to base or resupplying/landed at a rearm pad
			var act = self.CurrentActivity;
			if (act is ReturnToBase || act is Resupply || act is Land)
				return;

			if (aircraft.AtLandAltitude)
				return;

			self.QueueActivity(false, new ReturnToBase(self));
		}
	}

	// =========================================================================
	// 3c. BelugaDisrupted: Permanently halves a sea unit's speed per hit (stacking!)
	// =========================================================================
	[Desc("Tracks permanent stacking 50% speed reduction hits inflicted by Japanese Beluga Disruptors.")]
	public class BelugaDisruptedInfo : TraitInfo
	{
		[GrantedConditionReference]
		[Desc("Condition granted once this ship has been hit at least once by a Beluga Disruptor.")]
		public readonly string Condition = "beluga-disrupted";

		[Desc("Minimum speed percentage floor after repeated hits.")]
		public readonly int MinSpeedPercent = 6;

		public override object Create(ActorInitializer init) { return new BelugaDisrupted(init.Self, this); }
	}

	public class BelugaDisrupted : ISpeedModifier, ISync
	{
		readonly Actor self;
		readonly BelugaDisruptedInfo info;

		[Sync]
		int hitCount;
		int conditionToken = Actor.InvalidConditionToken;

		public BelugaDisrupted(Actor self, BelugaDisruptedInfo info)
		{
			this.self = self;
			this.info = info;
		}

		public void ApplyHit()
		{
			hitCount++;
			if (conditionToken == Actor.InvalidConditionToken && !string.IsNullOrEmpty(info.Condition))
				conditionToken = self.GrantCondition(info.Condition);
		}

		int ISpeedModifier.GetSpeedModifier()
		{
			if (hitCount <= 0)
				return 100;

			// Each Beluga hit permanently cuts remaining speed by 50%: 100 -> 50 -> 25 -> 13 -> 6
			// Pure deterministic integer halving (no floating-point Math.Pow across CPU architectures!)
			var shift = Math.Min(hitCount, 6);
			var pct = (100 + (1 << (shift - 1))) >> shift;
			return Math.Max(info.MinSpeedPercent, pct);
		}
	}

	// =========================================================================
	// 3d. MoralDistress: Causes afflicted armored units to drive randomly in
	//     uncontrollable circles for 60 seconds after Propaganda Leaflet drops
	// =========================================================================
	[Desc("Causes an armored unit to lose player control and drive erratically in circles while enabled.")]
	public class MoralDistressInfo : ConditionalTraitInfo
	{
		public override object Create(ActorInitializer init) { return new MoralDistress(init.Self, this); }
	}

	public class PanicDriveActivity : Activity
	{
		public PanicDriveActivity(Activity child)
		{
			if (child != null)
				QueueChild(child);
		}

		public override bool Tick(Actor self)
		{
			if (IsCanceling)
				return true;

			return TickChild(self);
		}
	}

	public class MoralDistress : ConditionalTrait<MoralDistressInfo>, ITick, IResolveOrder, IReloadModifier, IFirepowerModifier, ISync
	{
		readonly Mobile mobile;
		AttackBase[] attackBases;
		bool wasDistressed;
		[Sync]
		int swerveTicks;
		[Sync]
		int orbitAngle;

		public MoralDistress(Actor self, MoralDistressInfo info)
			: base(info)
		{
			mobile = self.TraitOrDefault<Mobile>();
			orbitAngle = (int)((self.ActorID % 12) * 85);
		}

		protected override void Created(Actor self)
		{
			base.Created(self);
			attackBases = self.TraitsImplementing<AttackBase>().ToArray();
		}

		protected override void TraitEnabled(Actor self)
		{
			base.TraitEnabled(self);
			self.CancelActivity();
			if (attackBases != null)
				foreach (var ab in attackBases)
					ab.OnStopOrder(self);
		}

		int IReloadModifier.GetReloadModifier() { return IsTraitDisabled ? 100 : 10000; }

		int IFirepowerModifier.GetFirepowerModifier() { return IsTraitDisabled ? 100 : 0; }

		void IResolveOrder.ResolveOrder(Actor self, Order order)
		{
			// Completely block player control while in moral distress
			if (!IsTraitDisabled)
				swerveTicks = 0;
		}

		void ITick.Tick(Actor self)
		{
			var distressed = !IsTraitDisabled;
			if (!distressed)
			{
				if (wasDistressed && self.CurrentActivity is PanicDriveActivity)
					self.CancelActivity();
				wasDistressed = false;
				return;
			}

			if (attackBases != null)
				foreach (var ab in attackBases)
					ab.OnStopOrder(self);

			if (!wasDistressed)
			{
				wasDistressed = true;
				swerveTicks = 0;
			}

			if (!self.IsInWorld || self.IsDead || mobile == null)
				return;

			// Override any non-panic player order immediately, or pick next circle waypoint
			var needsNewMove = !(self.CurrentActivity is PanicDriveActivity) || --swerveTicks <= 0;
			if (!needsNewMove)
				return;

			var rng = self.World.SharedRandom;
			// Advance bearing deterministically using integer WAngle (0..1023) so all CPUs pick identical cells!
			var dir = (self.ActorID % 2 == 0) ? 1 : -1;
			orbitAngle = (orbitAngle + dir * rng.Next(170, 355)) & 1023;

			CPos chosen = self.Location;
			for (var attempt = 0; attempt < 8; attempt++)
			{
				var ang = new WAngle((orbitAngle + attempt * 128) & 1023);
				var dist = rng.Next(3, 7);
				var dx = (ang.Cos() * dist) / 1024;
				var dy = (ang.Sin() * dist) / 1024;
				var cand = self.Location + new CVec(dx, dy);
				if (self.World.Map.Contains(cand) && mobile.CanEnterCell(cand))
				{
					chosen = cand;
					break;
				}
			}

			if (chosen != self.Location)
			{
				var moveAct = mobile.MoveTo(chosen, 1, evaluateNearestMovableCell: true);
				self.QueueActivity(false, new PanicDriveActivity(moveAct));
			}
			else
				self.CancelActivity();

			swerveTicks = rng.Next(22, 42);
		}
	}

	// =========================================================================
	// 3e. LooseAirstrikePower: Side-by-side multi-plane sortie with organic,
	//     deterministic formation jitter (used by Japan's 3-plane Propaganda Sortie)
	// =========================================================================
	[Desc("Airstrike support power whose planes fly loosely side-by-side with deterministic organic stagger.")]
	public class LooseAirstrikePowerInfo : SupportPowerInfo
	{
		[ActorReference(typeof(AircraftInfo))]
		public readonly string UnitType = "propplane";
		public readonly int SquadSize = 3;
		public readonly WVec SquadOffset = new(512, 4608, 0);
		public readonly int ForwardJitter = 640;
		public readonly int LateralJitter = 384;
		public readonly int QuantizedFacings = 8;
		public readonly WDist Cordon = new(5120);

		[ActorReference]
		public readonly string CameraActor = null;
		public readonly int CameraRemoveDelay = 175;
		public readonly bool UseDirectionalTarget = true;
		public readonly string DirectionArrowAnimation = null;
		public readonly string DirectionArrowPalette = "chrome";
		public readonly WDist BeaconDistanceOffset = WDist.FromCells(6);

		public override object Create(ActorInitializer init) { return new LooseAirstrikePower(init.Self, this); }
	}

	public class LooseAirstrikePower : SupportPower
	{
		readonly LooseAirstrikePowerInfo info;

		public LooseAirstrikePower(Actor self, LooseAirstrikePowerInfo info)
			: base(self, info)
		{
			this.info = info;
		}

		public override void SelectTarget(Actor self, string order, SupportPowerManager manager)
		{
			if (info.UseDirectionalTarget)
				self.World.OrderGenerator = new SelectDirectionalTarget(self.World, order, manager, Info.Cursor, info.DirectionArrowAnimation, info.DirectionArrowPalette);
			else
				base.SelectTarget(self, order, manager);
		}

		public override void Activate(Actor self, Order order, SupportPowerManager manager)
		{
			base.Activate(self, order, manager);

			var facing = info.UseDirectionalTarget && order.ExtraData != uint.MaxValue ? (WAngle?)WAngle.FromFacing((int)order.ExtraData) : null;
			SendSortie(self, order.Target.CenterPosition, facing);
		}

		void SendSortie(Actor self, WPos target, WAngle? facing)
		{
			var rng = self.World.SharedRandom;
			if (!facing.HasValue)
				facing = new WAngle(1024 * rng.Next(info.QuantizedFacings) / info.QuantizedFacings);

			var altitude = self.World.Map.Rules.Actors[info.UnitType].TraitInfo<AircraftInfo>().CruiseAltitude.Length;
			var attackRotation = WRot.FromYaw(facing.Value);
			var delta = new WVec(0, -1024, 0).Rotate(attackRotation);
			target += new WVec(0, 0, altitude);
			var startEdge = target - (self.World.Map.DistanceToEdge(target, -delta) + info.Cordon).Length * delta / 1024;
			var finishEdge = target + (self.World.Map.DistanceToEdge(target, delta) + info.Cordon).Length * delta / 1024;

			Actor camera = null;
			Beacon beacon = null;
			var aircraftInRange = new Dictionary<Actor, bool>();

			void OnEnterRange(Actor a)
			{
				if (info.CameraActor != null && camera == null && !aircraftInRange.Any(kv => kv.Value))
				{
					self.World.AddFrameEndTask(w =>
					{
						camera = w.CreateActor(info.CameraActor, new TypeDictionary
						{
							new LocationInit(self.World.Map.CellContaining(target)),
							new OwnerInit(self.Owner),
						});
					});
				}

				if (beacon != null)
				{
					var b = beacon;
					beacon = null;
					self.World.AddFrameEndTask(w => w.Remove(b));
				}

				aircraftInRange[a] = true;
			}

			void OnExitRange(Actor a)
			{
				aircraftInRange[a] = false;
				if (!aircraftInRange.Any(kv => kv.Value) && camera != null)
				{
					camera.QueueActivity(new Wait(info.CameraRemoveDelay));
					camera.QueueActivity(new RemoveSelf());
					camera = null;
				}
			}

			void OnRemovedFromWorld(Actor a)
			{
				aircraftInRange[a] = false;
				if (aircraftInRange.All(kv => !kv.Key.IsInWorld))
				{
					if (camera != null)
					{
						camera.QueueActivity(new Wait(info.CameraRemoveDelay));
						camera.QueueActivity(new RemoveSelf());
						camera = null;
					}

					if (beacon != null)
					{
						var b = beacon;
						beacon = null;
						self.World.AddFrameEndTask(w => w.Remove(b));
					}
				}
			}

			var planes = new List<(Actor Plane, WVec SpawnOffset)>();
			var so = info.SquadOffset;
			for (var i = -info.SquadSize / 2; i <= info.SquadSize / 2; i++)
			{
				if (i == 0 && (info.SquadSize & 1) == 0)
					continue;

				// Deterministic organic formation imperfection using SharedRandom:
				// planes fly loosely side-by-side, slightly staggered fore/aft and laterally
				var fwdJit = info.ForwardJitter > 0 ? rng.Next(-info.ForwardJitter, info.ForwardJitter + 1) : 0;
				var latJit = info.LateralJitter > 0 ? rng.Next(-info.LateralJitter, info.LateralJitter + 1) : 0;
				var spawnOffset = new WVec(i * so.Y + latJit, -Math.Abs(i) * so.X + fwdJit, 0).Rotate(attackRotation);
				var targetOffset = new WVec(i * so.Y + latJit, fwdJit / 2, 0).Rotate(attackRotation);

				var a = self.World.CreateActor(false, info.UnitType, new TypeDictionary
				{
					new CenterPositionInit(startEdge + spawnOffset),
					new OwnerInit(self.Owner),
					new FacingInit(facing.Value),
				});

				planes.Add((a, spawnOffset));
				aircraftInRange.Add(a, false);

				var attack = a.Trait<AttackBomber>();
				attack.SetTarget(target + targetOffset);
				attack.OnEnteredAttackRange += OnEnterRange;
				attack.OnExitedAttackRange += OnExitRange;
				attack.OnRemovedFromWorld += OnRemovedFromWorld;
			}

			self.World.AddFrameEndTask(w =>
			{
				PlayLaunchSounds();

				Actor distanceTestActor = null;
				foreach (var (a, spawnOffset) in planes)
				{
					w.Add(a);
					a.QueueActivity(new Fly(a, Target.FromPos(target + spawnOffset)));
					a.QueueActivity(new Fly(a, Target.FromPos(finishEdge + spawnOffset)));
					a.QueueActivity(new RemoveSelf());
					distanceTestActor = a;
				}

				if (Info.DisplayBeacon && distanceTestActor != null)
				{
					var distance = (target - startEdge).HorizontalLength;
					beacon = new Beacon(
						self.Owner,
						target - new WVec(0, 0, altitude),
						Info.BeaconPaletteIsPlayerPalette,
						Info.BeaconPalette,
						Info.BeaconImage,
						Info.BeaconPoster,
						Info.BeaconPosterPalette,
						Info.BeaconSequence,
						Info.ArrowSequence,
						Info.CircleSequence,
						Info.ClockSequence,
						() => 1 - ((distanceTestActor.CenterPosition - target).HorizontalLength - info.BeaconDistanceOffset.Length) * 1f / distance,
						Info.BeaconDelay);

					w.Add(beacon);
				}
			});
		}
	}

	// =========================================================================
	// 3f. Disoriented: Completely disorients/blinds a unit for 5 seconds
	//     (cannot move, fire, or take action) with anti-permastun cooldown!
	// =========================================================================
	[Desc("Disorients or blinds a unit so it cannot move, fire, or take action while enabled (used by Subterranean Driller exit & Japan Chem Tank).")]
	public class DisorientedInfo : ConditionalTraitInfo
	{
		[Desc("Ticks of immunity against re-blinding by Chemical Tanks after recovering (100 = 4 seconds).")]
		public readonly int ReblindImmunityTicks = 100;

		public override object Create(ActorInitializer init) { return new Disoriented(this); }
	}

	public class Disoriented : ConditionalTrait<DisorientedInfo>, ISpeedModifier, IReloadModifier, IFirepowerModifier, ITick, IResolveOrder, ISync
	{
		AttackBase[] attackBases;

		[Sync]
		bool wasDisoriented;

		[Sync]
		int immuneUntilTick;

		public Disoriented(DisorientedInfo info)
			: base(info) { }

		public bool IsActive => !IsTraitDisabled;
		public bool IsChemImmune(World world) => !IsTraitDisabled || world.WorldTick < immuneUntilTick;

		protected override void Created(Actor self)
		{
			base.Created(self);
			attackBases = self.TraitsImplementing<AttackBase>().ToArray();
		}

		protected override void TraitEnabled(Actor self)
		{
			base.TraitEnabled(self);
			wasDisoriented = true;
			self.CancelActivity();
			if (attackBases != null)
				foreach (var ab in attackBases)
					ab.OnStopOrder(self);
		}

		protected override void TraitDisabled(Actor self)
		{
			base.TraitDisabled(self);
			if (wasDisoriented)
				immuneUntilTick = self.World.WorldTick + Info.ReblindImmunityTicks;
			wasDisoriented = false;
		}

		int ISpeedModifier.GetSpeedModifier() { return IsTraitDisabled ? 100 : 0; }
		int IReloadModifier.GetReloadModifier() { return IsTraitDisabled ? 100 : 10000; }
		int IFirepowerModifier.GetFirepowerModifier() { return IsTraitDisabled ? 100 : 0; }

		void IResolveOrder.ResolveOrder(Actor self, Order order)
		{
			if (!IsTraitDisabled)
			{
				self.CancelActivity();
				if (attackBases != null)
					foreach (var ab in attackBases)
						ab.OnStopOrder(self);
			}
		}

		void ITick.Tick(Actor self)
		{
			if (!IsTraitDisabled)
			{
				if (self.CurrentActivity != null)
					self.CancelActivity();

				if (attackBases != null)
					foreach (var ab in attackBases)
						ab.OnStopOrder(self);
			}
		}
	}

	// =========================================================================
	// 3g. SubterraneanDriller: Canadian single-use stealth tunnel-boring transport.
	//     Carries 1 infantry, burrows underground (ally-visible, enemy-hidden),
	//     tunnels to clicked land destination, shakes nearby screens/ground as
	//     an emergence warning, pops up, unloads passenger (disoriented 5s),
	//     and breaks down!
	// =========================================================================
	[Desc("Allows a transport to burrow underground, tunnel unseen by enemies to a chosen land destination, shake the ground before popping up, unload its passenger disoriented for 5s, and break down.")]
	public class SubterraneanDrillerInfo : TraitInfo, Requires<MobileInfo>, Requires<CargoInfo>
	{
		[GrantedConditionReference]
		[Desc("Condition granted while completely underground (drives Cloak, disables Targetable & Mobile).")]
		public readonly string UndergroundCondition = "underground";

		[GrantedConditionReference]
		[Desc("Condition granted while actively burrowing or surfacing (locks normal Mobile driving).")]
		public readonly string TransitionCondition = "drilling";

		[Desc("Ticks spent burrowing down into the earth (20 = 0.8s).")]
		public readonly int BurrowTicks = 20;

		[Desc("Ticks of ground-shaking emergence warning before popping up (55 = 2.2s).")]
		public readonly int SurfacingWarningTicks = 55;

		[Desc("Underground tunneling speed in WDist per tick.")]
		public readonly int TunnelSpeed = 96;

		[Desc("Ticks of disorientation applied to the disembarking passenger (125 = 5 seconds).")]
		public readonly int PassengerDisorientTicks = 125;

		[Desc("ExternalCondition name granted to the passenger upon surfacing.")]
		public readonly string DisorientCondition = "disoriented";

		[Desc("Ticks after surfacing & unloading before this single-use driller breaks down (18 = 0.72s).")]
		public readonly int BreakdownDelayTicks = 18;

		[Desc("Sound played when burrowing underground and popping up.")]
		public readonly string BurrowSound = "quake_burrow.wav";

		[Desc("Sound played during emergence warning shakes.")]
		public readonly string RumbleSound = "quake_rumble.wav";

		[Desc("Screen shake intensity when surfacing (attenuates naturally with distance to nearby players).")]
		public readonly int ShakeIntensity = 10;

		public override object Create(ActorInitializer init) { return new SubterraneanDriller(init.Self, this); }
	}

	public class SubterraneanDriller : IIssueOrder, IResolveOrder, IIssueDeployOrder, ITick, INotifyCreated, IOrderVoice, ISync
	{
		// Phases: 0=Surface, 1=Burrowing, 2=Underground, 3=SurfacingWarning, 4=BreakingDown
		const int PhaseSurface = 0;
		const int PhaseBurrowing = 1;
		const int PhaseUnderground = 2;
		const int PhaseSurfacing = 3;
		const int PhaseBreakingDown = 4;

		readonly Actor self;
		readonly SubterraneanDrillerInfo info;
		Mobile mobile;
		Cargo cargo;

		[Sync]
		int phase = PhaseSurface;

		[Sync]
		int phaseTicks;

		[Sync]
		bool hasDestination;

		[Sync]
		CPos destCell;

		int undergroundToken = Actor.InvalidConditionToken;
		int transitionToken = Actor.InvalidConditionToken;

		public SubterraneanDriller(Actor self, SubterraneanDrillerInfo info)
		{
			this.self = self;
			this.info = info;
		}

		void INotifyCreated.Created(Actor self)
		{
			mobile = self.Trait<Mobile>();
			cargo = self.Trait<Cargo>();
		}

		bool IsValidLandDestination(CPos cell)
		{
			if (!self.World.Map.Contains(cell))
				return false;

			var terrain = self.World.Map.GetTerrainInfo(cell).Type;
			if (terrain == "Water" || terrain == "Rock" || terrain == "Wall" || terrain == "Tree")
				return false;

			// Allow tunneling to any land cell the driller could stand on (ignoring mobile actors along the way)
			return mobile.CanEnterCell(cell, self, BlockedByActor.Immovable);
		}

		CPos FindNearestFreeEmergeCell(CPos center)
		{
			if (mobile.CanEnterCell(center, self, BlockedByActor.All))
				return center;

			for (var r = 1; r <= 4; r++)
			{
				foreach (var cell in self.World.Map.FindTilesInAnnulus(center, r, r))
				{
					if (self.World.Map.Contains(cell) && mobile.CanEnterCell(cell, self, BlockedByActor.All))
						return cell;
				}
			}

			return center;
		}

		IEnumerable<IOrderTargeter> IIssueOrder.Orders
		{
			get
			{
				yield return new DeployOrderTargeter("BurrowSubterranean", 15,
					() => (phase == PhaseSurface || (phase == PhaseUnderground && IsValidLandDestination(self.World.Map.CellContaining(self.CenterPosition))))
						? "deploy" : "deploy-blocked");

				yield return new TunnelMoveOrderTargeter(this);
			}
		}

		Order IIssueOrder.IssueOrder(Actor self, IOrderTargeter order, in Target target, bool queued)
		{
			if (order.OrderID == "BurrowSubterranean")
				return new Order("BurrowSubterranean", self, false);

			if (order.OrderID == "TunnelToCell")
				return new Order("TunnelToCell", self, target, false);

			return null;
		}

		Order IIssueDeployOrder.IssueDeployOrder(Actor self, bool queued)
		{
			return new Order("BurrowSubterranean", self, false);
		}

		bool IIssueDeployOrder.CanIssueDeployOrder(Actor self, bool queued)
		{
			return phase == PhaseSurface || phase == PhaseUnderground;
		}

		string IOrderVoice.VoicePhraseForOrder(Actor self, Order order)
		{
			if (order.OrderString == "BurrowSubterranean" || order.OrderString == "TunnelToCell")
				return "Action";

			return null;
		}

		void IResolveOrder.ResolveOrder(Actor self, Order order)
		{
			if (order.OrderString == "BurrowSubterranean")
			{
				if (phase == PhaseSurface)
				{
					StartBurrowing();
				}
				else if (phase == PhaseUnderground)
				{
					var cur = self.World.Map.CellContaining(self.CenterPosition);
					if (IsValidLandDestination(cur))
					{
						destCell = cur;
						hasDestination = false;
						StartSurfacingWarning();
					}
				}
			}
			else if (order.OrderString == "TunnelToCell" && phase == PhaseUnderground && order.Target.Type != TargetType.Invalid)
			{
				var cell = self.World.Map.CellContaining(order.Target.CenterPosition);
				if (IsValidLandDestination(cell))
				{
					destCell = cell;
					hasDestination = true;
				}
			}
			else if (order.OrderString == "Stop" && phase == PhaseUnderground)
			{
				hasDestination = false;
			}
		}

		void StartBurrowing()
		{
			phase = PhaseBurrowing;
			phaseTicks = info.BurrowTicks;
			hasDestination = false;
			self.CancelActivity();

			if (transitionToken == Actor.InvalidConditionToken && !string.IsNullOrEmpty(info.TransitionCondition))
				transitionToken = self.GrantCondition(info.TransitionCondition);

			var pos = self.CenterPosition;
			if (!string.IsNullOrEmpty(info.BurrowSound))
				Game.Sound.Play(SoundType.World, info.BurrowSound, pos);

			self.World.AddFrameEndTask(w =>
			{
				w.Add(new SpriteEffect(pos, w, "smokey", "idle", "effect"));
				w.Add(new SpriteEffect(pos, w, "explosion", "artillery_explosion", "effect"));
			});
		}

		void EnterUnderground()
		{
			phase = PhaseUnderground;
			phaseTicks = 0;

			// Remove ground blocking footprint so units can drive cleanly over the underground driller
			mobile.RemoveInfluence();

			if (undergroundToken == Actor.InvalidConditionToken && !string.IsNullOrEmpty(info.UndergroundCondition))
				undergroundToken = self.GrantCondition(info.UndergroundCondition);

			if (transitionToken != Actor.InvalidConditionToken)
				transitionToken = self.RevokeCondition(transitionToken);
		}

		void StartSurfacingWarning()
		{
			phase = PhaseSurfacing;
			phaseTicks = info.SurfacingWarningTicks;
			hasDestination = false;

			if (transitionToken == Actor.InvalidConditionToken && !string.IsNullOrEmpty(info.TransitionCondition))
				transitionToken = self.GrantCondition(info.TransitionCondition);

			TriggerEmergenceTremor(self.World.Map.CenterOfCell(destCell), spawnCrack: true);
		}

		void TriggerEmergenceTremor(WPos emergePos, bool spawnCrack)
		{
			// Proximity-attenuated screen shake (ScreenShaker scales by 1/distance^2 to viewport!)
			self.World.WorldActor.TraitOrDefault<ScreenShaker>()?.AddEffect(32, emergePos, info.ShakeIntensity);

			if (!string.IsNullOrEmpty(info.RumbleSound))
				Game.Sound.Play(SoundType.World, info.RumbleSound, emergePos);

			var rng = Game.CosmeticRandom;
			self.World.AddFrameEndTask(w =>
			{
				if (spawnCrack)
					w.Add(new OpenRA.Mods.Ratc.Warheads.QuakeCrackEffect(w, emergePos, "quakecrack", "idle", "effect", 375));

				for (var i = 0; i < 3; i++)
				{
					var off = new WVec(rng.Next(-380, 381), rng.Next(-380, 381), 64);
					w.Add(new SpriteEffect(emergePos + off, w, "smokey", "idle", "effect"));
				}
			});
		}

		public void ForceEmergencySurface()
		{
			if (phase == PhaseUnderground || phase == PhaseBurrowing)
			{
				destCell = self.World.Map.CellContaining(self.CenterPosition);
				FinishSurfacingAndUnload();
			}
		}

		void FinishSurfacingAndUnload()
		{
			var emergeCell = FindNearestFreeEmergeCell(destCell);
			var emergePos = self.World.Map.CenterOfCell(emergeCell);

			// Pop back onto the surface!
			if (undergroundToken != Actor.InvalidConditionToken)
				undergroundToken = self.RevokeCondition(undergroundToken);

			mobile.SetPosition(self, emergeCell);

			if (!string.IsNullOrEmpty(info.BurrowSound))
				Game.Sound.Play(SoundType.World, info.BurrowSound, emergePos);

			self.World.WorldActor.TraitOrDefault<ScreenShaker>()?.AddEffect(24, emergePos, info.ShakeIntensity + 2);
			self.World.AddFrameEndTask(w =>
			{
				w.Add(new SpriteEffect(emergePos, w, "explosion", "artillery_explosion", "effect"));
				w.Add(new SpriteEffect(emergePos + new WVec(0, 0, 96), w, "smokey", "idle", "effect"));
			});

			// Unload the 1 infantry passenger & disorient them for 5 seconds!
			if (cargo != null && !cargo.IsEmpty())
			{
				var passenger = cargo.Unload(self);
				if (passenger != null && !passenger.IsDead && !passenger.Disposed)
				{
					var pPos = passenger.TraitOrDefault<IPositionable>();
					var dropCell = emergeCell;
					if (pPos != null)
					{
						var found = false;
						for (var r = 1; r <= 3 && !found; r++)
						{
							foreach (var c in self.World.Map.FindTilesInAnnulus(emergeCell, r, r))
							{
								if (self.World.Map.Contains(c) && pPos.CanEnterCell(c, self, BlockedByActor.All))
								{
									dropCell = c;
									found = true;
									break;
								}
							}
						}

						var sharesCell = passenger.Info.TraitInfo<IPositionableInfo>().SharesCell;
						var subCell = sharesCell ? self.World.ActorMap.FreeSubCell(dropCell) : SubCell.FullCell;
						pPos.SetPosition(passenger, dropCell, subCell);
					}

					self.World.AddFrameEndTask(w =>
					{
						if (passenger.IsDead || passenger.Disposed)
							return;

						if (!passenger.IsInWorld)
							w.Add(passenger);

						// Disorient passenger for 5 seconds (125 ticks) after exiting the subterranean driller!
						var ext = passenger.TraitsImplementing<ExternalCondition>()
							.FirstOrDefault(t => t.Info.Condition == info.DisorientCondition && t.CanGrantCondition(self));
						if (ext != null)
							ext.GrantCondition(passenger, self, info.PassengerDisorientTicks);
					});
				}
			}

			// Single-use driller breaks down shortly after surfacing & releasing its passenger
			phase = PhaseBreakingDown;
			phaseTicks = info.BreakdownDelayTicks;
		}

		void ITick.Tick(Actor self)
		{
			if (!self.IsInWorld || self.IsDead)
				return;

			if (phase == PhaseBurrowing)
			{
				// Prevent Cargo's simultaneous Deploy->Unload activity from ejecting the passenger while burrowing
				if (self.CurrentActivity != null)
					self.CancelActivity();

				if (phaseTicks % 6 == 0)
				{
					var pos = self.CenterPosition;
					self.World.AddFrameEndTask(w => w.Add(new SpriteEffect(pos, w, "smokey", "idle", "effect")));
				}

				if (--phaseTicks <= 0)
					EnterUnderground();

				return;
			}

			if (phase == PhaseUnderground)
			{
				if (self.CurrentActivity != null)
					self.CancelActivity();

				if (!hasDestination)
					return;

				var targetPos = self.World.Map.CenterOfCell(destCell);
				var diff = targetPos - self.CenterPosition;
				var distSq = diff.HorizontalLengthSquared;
				var speed = (long)info.TunnelSpeed;

				if (distSq <= speed * speed)
				{
					mobile.SetCenterPosition(self, targetPos);
					hasDestination = false;
					StartSurfacingWarning();
					return;
				}

				var dist = diff.HorizontalLength;
				if (dist > 0)
				{
					var step = new WVec((int)(diff.X * speed / dist), (int)(diff.Y * speed / dist), 0);
					mobile.SetCenterPosition(self, self.CenterPosition + step);
					mobile.Facing = diff.Yaw;
				}

				return;
			}

			if (phase == PhaseSurfacing)
			{
				if (self.CurrentActivity != null)
					self.CancelActivity();

				// Keep pulsing ground-shake & dust puffs every 18 ticks during the 2.2s warning window!
				if (phaseTicks > 0 && phaseTicks < info.SurfacingWarningTicks && phaseTicks % 18 == 0)
					TriggerEmergenceTremor(self.World.Map.CenterOfCell(destCell), spawnCrack: false);

				if (--phaseTicks <= 0)
					FinishSurfacingAndUnload();

				return;
			}

			if (phase == PhaseBreakingDown)
			{
				if (phaseTicks % 5 == 0)
				{
					var pos = self.CenterPosition;
					self.World.AddFrameEndTask(w => w.Add(new SpriteEffect(pos, w, "smokey", "idle", "effect")));
				}

				if (--phaseTicks <= 0)
				{
					// Clean mechanical breakdown of the single-use driller (no friendly splash damage!)
					self.World.AddFrameEndTask(w =>
					{
						if (!self.IsDead && !self.Disposed)
							self.Kill(self);
					});
				}
			}
		}

		sealed class TunnelMoveOrderTargeter : IOrderTargeter
		{
			readonly SubterraneanDriller driller;

			public TunnelMoveOrderTargeter(SubterraneanDriller driller)
			{
				this.driller = driller;
			}

			public string OrderID => "TunnelToCell";
			public int OrderPriority => 20;
			public bool IsQueued => false;
			public bool TargetOverridesSelection(Actor self, in Target target, List<Actor> actorsAt, CPos xy, TargetModifiers modifiers) => true;

			public bool CanTarget(Actor self, in Target target, ref TargetModifiers modifiers, ref string cursor)
			{
				if (driller.phase != PhaseUnderground || target.Type == TargetType.Invalid)
					return false;

				if (target.Type == TargetType.Actor && target.Actor == self)
					return false;

				var cell = self.World.Map.CellContaining(target.CenterPosition);
				if (driller.IsValidLandDestination(cell))
				{
					cursor = "move";
					return true;
				}

				cursor = "move-blocked";
				return true;
			}
		}
	}

	// =========================================================================
	// 3h. IceWallRicochet: Canadian Ice Wall reflects every 6th hit back at
	//     its attacker for 50% of the incoming shot's damage!
	// =========================================================================
	[Desc("Reflects every Nth incoming shot back at its attacker for a percentage of the original damage.")]
	public class IceWallRicochetInfo : TraitInfo
	{
		[Desc("Bounce every Nth incoming hit back at the attacker.")]
		public readonly int ReflectEveryNthHit = 6;

		[Desc("Percentage of incoming damage reflected back at the attacker (50 = half damage).")]
		public readonly int ReflectDamagePercent = 50;

		[Desc("Sound played when an incoming shot ricochets off the ice wall.")]
		public readonly string RicochetSound = "iceblast.wav";

		public override object Create(ActorInitializer init) { return new IceWallRicochet(this); }
	}

	public class IceWallRicochet : INotifyDamage, ISync
	{
		readonly IceWallRicochetInfo info;

		[Sync]
		int hitCount;

		public IceWallRicochet(IceWallRicochetInfo info)
		{
			this.info = info;
		}

		void INotifyDamage.Damaged(Actor self, AttackInfo e)
		{
			if (e.Damage.Value <= 0 || e.Attacker == null || e.Attacker == self || e.Attacker.IsDead || e.Attacker.Disposed || !e.Attacker.IsInWorld)
				return;

			// Prevent bouncing off non-combatant world actors or infinite wall-to-wall ricochet loops
			if (e.Attacker.TraitOrDefault<Health>() == null || e.Attacker.TraitOrDefault<IceWallRicochet>() != null)
				return;

			hitCount++;
			if (hitCount < info.ReflectEveryNthHit)
				return;

			hitCount = 0;
			var reflectDamage = Math.Max(1, e.Damage.Value * info.ReflectDamagePercent / 100);
			var attacker = e.Attacker;
			var srcPos = self.CenterPosition + new WVec(0, 0, 256);
			var dstPos = attacker.CenterPosition + new WVec(0, 0, 256);

			if (!string.IsNullOrEmpty(info.RicochetSound))
				Game.Sound.Play(SoundType.World, info.RicochetSound, srcPos);

			self.World.AddFrameEndTask(w =>
			{
				if (!attacker.IsDead && !attacker.Disposed && attacker.IsInWorld)
					attacker.InflictDamage(self, new Damage(reflectDamage));

				w.Add(new OpenRA.Mods.Ratc.Warheads.AuroraBeamEffect(
					srcPos, dstPos, 10, new WDist(42), Color.FromArgb(245, 195, 250, 255),
					new WDist(108), Color.FromArgb(145, 70, 225, 255)));
				w.Add(new SpriteEffect(srcPos, w, "explosion", "ice_burst", "effect"));
				w.Add(new SpriteEffect(dstPos, w, "explosion", "ice_burst", "effect"));
			});
		}
	}

	// =========================================================================
	// 3i. NavalMineRearmer: Rearms Sea Miners safely alongside a Naval Yard
	//     WITHOUT driving into SYRD's impassable 3x3 center footprint!
	// =========================================================================
	[Desc("Allows naval minelayers to rearm cleanly adjacent to friendly Naval Yards without getting stuck inside the building footprint.")]
	public class NavalMineRearmerInfo : TraitInfo, Requires<AmmoPoolInfo>, Requires<MobileInfo>
	{
		[ActorReference]
		[Desc("Friendly naval buildings this ship can rearm alongside.")]
		public readonly HashSet<string> RearmActors = new() { "syrd" };

		[Desc("Maximum distance from the naval yard center to passively rearm mines alongside the pier.")]
		public readonly WDist RearmRange = new(3584);

		[Desc("Ticks between loading each sea mine while alongside the pier (20 = 0.8s).")]
		public readonly int ReloadInterval = 20;

		[Desc("AmmoPool name to refill.")]
		public readonly string AmmoPoolName = "primary";

		public override object Create(ActorInitializer init) { return new NavalMineRearmer(this); }
	}

	public class NavalMineRearmer : ITick, INotifyCreated, IIssueOrder, IResolveOrder, IOrderVoice, ISync
	{
		readonly NavalMineRearmerInfo info;
		AmmoPool ammoPool;

		[Sync]
		int reloadTicks;

		public NavalMineRearmer(NavalMineRearmerInfo info)
		{
			this.info = info;
		}

		void INotifyCreated.Created(Actor self)
		{
			ammoPool = self.TraitsImplementing<AmmoPool>().FirstOrDefault(p => p.Info.Name == info.AmmoPoolName);
		}

		bool IsValidRearmYard(Actor self, Actor target)
		{
			return target != null && !target.IsDead && target.IsInWorld && !target.Disposed
				&& self.Owner.RelationshipWith(target.Owner) == PlayerRelationship.Ally
				&& info.RearmActors.Contains(target.Info.Name.ToLowerInvariant());
		}

		IEnumerable<IOrderTargeter> IIssueOrder.Orders
		{
			get
			{
				yield return new NavalRearmOrderTargeter(this);
			}
		}

		Order IIssueOrder.IssueOrder(Actor self, IOrderTargeter order, in Target target, bool queued)
		{
			if (order.OrderID == "NavalRearm")
				return new Order(order.OrderID, self, target, queued);

			return null;
		}

		string IOrderVoice.VoicePhraseForOrder(Actor self, Order order)
		{
			return order.OrderString == "NavalRearm" ? "Action" : null;
		}

		void IResolveOrder.ResolveOrder(Actor self, Order order)
		{
			if (order.OrderString != "NavalRearm" || order.Target.Type != TargetType.Actor)
				return;

			if (!IsValidRearmYard(self, order.Target.Actor))
				return;

			self.QueueActivity(order.Queued, new MoveAdjacentTo(self, order.Target));
			self.ShowTargetLines();
		}

		sealed class NavalRearmOrderTargeter : IOrderTargeter
		{
			readonly NavalMineRearmer rearm;

			public NavalRearmOrderTargeter(NavalMineRearmer rearm) { this.rearm = rearm; }

			public string OrderID => "NavalRearm";
			public int OrderPriority => 6;
			public bool IsQueued => false;
			public bool TargetOverridesSelection(Actor self, in Target target, List<Actor> actorsAt, CPos xy, TargetModifiers modifiers) => true;

			public bool CanTarget(Actor self, in Target target, ref TargetModifiers modifiers, ref string cursor)
			{
				if (rearm.ammoPool == null || rearm.ammoPool.HasFullAmmo)
					return false;

				if (target.Type != TargetType.Actor || !rearm.IsValidRearmYard(self, target.Actor))
					return false;

				cursor = "enter";
				return true;
			}
		}

		Actor FindNearestRearmYard(Actor self)
		{
			return self.World.Actors
				.Where(a => !a.IsDead && a.IsInWorld && !a.Disposed
					&& self.Owner.RelationshipWith(a.Owner) == PlayerRelationship.Ally
					&& info.RearmActors.Contains(a.Info.Name.ToLowerInvariant()))
				.OrderBy(a => (a.CenterPosition - self.CenterPosition).HorizontalLengthSquared)
				.ThenBy(a => a.ActorID)
				.FirstOrDefault();
		}

		void ITick.Tick(Actor self)
		{
			if (!self.IsInWorld || self.IsDead || ammoPool == null)
				return;

			// 1. Intercept LayMines BEFORE it forces the ship into SYRD's impassable center cell!
			if (!ammoPool.HasAmmo && self.CurrentActivity is LayMines)
			{
				var yard = FindNearestRearmYard(self);
				self.CancelActivity();
				if (yard != null)
					self.QueueActivity(false, new MoveAdjacentTo(self, Target.FromActor(yard)));
				return;
			}

			// 2. Also abort any Resupply activity targeting a naval yard (which tries to sit inside SYRD!)
			if (self.CurrentActivity != null && self.CurrentActivity.GetType() == typeof(Resupply))
			{
				self.CancelActivity();
				return;
			}

			// 3. Reload sea mines smoothly whenever docked/adjacent alongside any friendly Naval Yard!
			if (!ammoPool.HasFullAmmo)
			{
				var yard = FindNearestRearmYard(self);
				if (yard != null && (yard.CenterPosition - self.CenterPosition).HorizontalLengthSquared <= (long)info.RearmRange.Length * info.RearmRange.Length)
				{
					reloadTicks++;
					if (reloadTicks >= info.ReloadInterval)
					{
						reloadTicks = 0;
						ammoPool.GiveAmmo(self, 1);
						if (!string.IsNullOrEmpty(ammoPool.Info.RearmSound))
							Game.Sound.PlayToPlayer(SoundType.World, self.Owner, ammoPool.Info.RearmSound, self.CenterPosition);
					}
				}
				else
					reloadTicks = 0;
			}
			else
				reloadTicks = 0;
		}
	}

	// =========================================================================
	// 3j. NuclearSabotagePower: Dr. David Evans' deployed cyber-uplink power.
	//     Every 5 minutes, targets an enemy nuclear missile silo:
	//     - 15% chance: triggers catastrophic nuke detonation inside their silo!
	//     - 50% chance: virus destroys the missile & restarts enemy launch timer!
	//     - 35% chance: firewall blocks the hack attempt.
	// =========================================================================
	[Desc("Dr. David Evans' cyber-sabotage support power targeting enemy nuclear missile silos.")]
	public class NuclearSabotagePowerInfo : SupportPowerInfo
	{
		[Desc("Chance (0-100) that the virus detonates the enemy nuke right inside its silo (15%).")]
		public readonly int SiloExplodeChance = 15;

		[Desc("Chance (0-100) that the virus safely destroys the missile and restarts the enemy countdown (50%).")]
		public readonly int VirusResetChance = 50;

		[Desc("Snap search radius around the clicked target cell to lock onto an enemy missile silo.")]
		public readonly WDist TargetSnapRadius = WDist.FromCells(3);

		[Desc("Fallback weapon used if a hacked silo has no valid MissileWeapon defined.")]
		[WeaponReference]
		public readonly string FallbackExplodeWeapon = "Atomic";

		public override object Create(ActorInitializer init) { return new NuclearSabotagePower(init.Self, this); }
	}

	public class NuclearSabotagePower : SupportPower
	{
		readonly NuclearSabotagePowerInfo sabInfo;

		public NuclearSabotagePower(Actor self, NuclearSabotagePowerInfo info)
			: base(self, info)
		{
			sabInfo = info;
		}

		public static Actor FindEnemyNukeSilo(World world, Player caster, WPos pos, WDist radius, bool requireExplored = false)
		{
			return world.FindActorsOnCircle(pos, radius)
				.Where(a => !a.IsDead && a.IsInWorld && !a.Disposed
					&& !a.Owner.NonCombatant
					&& caster.RelationshipWith(a.Owner) == PlayerRelationship.Enemy
					&& a.TraitsImplementing<SupportPower>().Any(sp => sp.Info is NukePowerInfo)
					&& (!requireExplored || caster.Shroud.IsExplored(a.Location)))
				.OrderBy(a => (a.CenterPosition - pos).HorizontalLengthSquared)
				.ThenBy(a => a.ActorID)
				.FirstOrDefault();
		}

		public override void SelectTarget(Actor self, string order, SupportPowerManager manager)
		{
			self.World.OrderGenerator = new SelectNuclearSiloTarget(order, manager, sabInfo.Cursor, MouseButton.Left, sabInfo.TargetSnapRadius);
		}

		static void ResetEnemySiloTimers(Actor silo)
		{
			var enemySpm = silo.Owner.PlayerActor.TraitOrDefault<SupportPowerManager>();
			if (enemySpm == null)
				return;

			var siloNukes = silo.TraitsImplementing<SupportPower>().Where(sp => sp.Info is NukePowerInfo).ToHashSet();
			var notifiedReadyField = typeof(SupportPowerInstance).GetField("notifiedReady", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
			foreach (var spInst in enemySpm.Powers.Values)
			{
				if (spInst.Instances.Any(inst => siloNukes.Contains(inst)))
				{
					spInst.ResetTimer();
					notifiedReadyField?.SetValue(spInst, false);
				}
			}
		}

		static void NotifyTeams(World world, Player caster, Player victimOwner, string allyMsg, string enemyMsg, string sound)
		{
			var local = world.LocalPlayer;
			if (local != null && !local.Spectating)
			{
				if (caster.IsAlliedWith(local))
				{
					TextNotificationsManager.AddTransientLine(allyMsg, local);
					if (!string.IsNullOrEmpty(sound))
						Game.Sound.Play(SoundType.UI, sound);
				}
				else if (victimOwner.IsAlliedWith(local))
				{
					TextNotificationsManager.AddTransientLine(enemyMsg, local);
					if (!string.IsNullOrEmpty(sound))
						Game.Sound.Play(SoundType.UI, sound);
				}
			}
		}

		public override void Activate(Actor self, Order order, SupportPowerManager manager)
		{
			base.Activate(self, order, manager);

			var world = self.World;
			var caster = self.Owner;
			var clickPos = order.Target.Type != TargetType.Invalid ? order.Target.CenterPosition : self.CenterPosition;
			var silo = FindEnemyNukeSilo(world, caster, clickPos, sabInfo.TargetSnapRadius, requireExplored: false);

			// Cyber-uplink beam from Dr. David's antenna dish skyward + down onto the target
			var dishTop = self.CenterPosition + new WVec(0, 0, 768);
			var skyUp = dishTop + new WVec(0, 0, 6144);
			Game.Sound.Play(SoundType.World, "tesla1.aud", dishTop);

			if (silo == null)
			{
				world.AddFrameEndTask(w =>
				{
					w.Add(new OpenRA.Mods.Ratc.Warheads.AuroraBeamEffect(
						dishTop, skyUp, 14, new WDist(42), Color.FromArgb(245, 75, 240, 255),
						new WDist(108), Color.FromArgb(145, 45, 195, 255)));
				});
				if (world.LocalPlayer != null && caster.IsAlliedWith(world.LocalPlayer))
					TextNotificationsManager.AddTransientLine("No enemy nuclear silo detected at target coordinates.", world.LocalPlayer);
				return;
			}

			var siloPos = silo.CenterPosition;
			var siloSky = siloPos + new WVec(0, 0, 6144);
			var victimOwner = silo.Owner;
			var roll = world.SharedRandom.Next(100);

			world.AddFrameEndTask(w =>
			{
				// Uplink signal from David's antenna + downlink strike onto enemy silo!
				w.Add(new OpenRA.Mods.Ratc.Warheads.AuroraBeamEffect(
					dishTop, skyUp, 18, new WDist(46), Color.FromArgb(245, 80, 245, 255),
					new WDist(116), Color.FromArgb(150, 40, 200, 255)));
				w.Add(new OpenRA.Mods.Ratc.Warheads.AuroraBeamEffect(
					siloSky, siloPos + new WVec(0, 0, 256), 22, new WDist(54), Color.FromArgb(250, 95, 250, 255),
					new WDist(136), Color.FromArgb(165, 255, 70, 95)));
				w.Add(new SpriteEffect(siloPos + new WVec(0, 0, 256), w, "explosion", "ice_burst", "effect"));
			});

			if (roll < sabInfo.SiloExplodeChance)
			{
				// 15% CATASTROPHIC OUTCOME: Nuke detonates right inside the enemy's own silo!
				ResetEnemySiloTimers(silo);
				var nukeInfo = silo.TraitsImplementing<SupportPower>()
					.Select(sp => sp.Info)
					.OfType<NukePowerInfo>()
					.FirstOrDefault();
				var weaponName = nukeInfo != null && !string.IsNullOrEmpty(nukeInfo.MissileWeapon)
					? nukeInfo.MissileWeapon.ToLowerInvariant()
					: sabInfo.FallbackExplodeWeapon.ToLowerInvariant();

				world.AddFrameEndTask(w =>
				{
					if (w.Map.Rules.Weapons.TryGetValue(weaponName, out var weapon))
					{
						var args = new WarheadArgs
						{
							Weapon = weapon,
							DamageModifiers = Array.Empty<int>(),
							Source = siloPos,
							SourceActor = self,
							WeaponTarget = Target.FromPos(siloPos)
						};
						weapon.Impact(Target.FromPos(siloPos), args);
					}

					if (!silo.IsDead && !silo.Disposed)
						silo.Kill(self);
				});

				Game.Sound.Play(SoundType.World, "kaboom1.aud", siloPos);
				NotifyTeams(world, caster, victimOwner,
					"CRITICAL HACK! Dr. David Evans detonated the enemy nuke inside its silo!",
					"CRITICAL SABOTAGE! Dr. David Evans hacked your silo — missile detonated inside!",
					"kaboom1.aud");
			}
			else if (roll < sabInfo.SiloExplodeChance + sabInfo.VirusResetChance)
			{
				// 50% VIRUS SABOTAGE OUTCOME: Destroys armed/charging missile & restarts enemy launch counter!
				ResetEnemySiloTimers(silo);
				Game.Sound.Play(SoundType.World, "iceblast.wav", siloPos);
				NotifyTeams(world, caster, victimOwner,
					"SABOTAGE SUCCESS! Dr. David Evans infected the enemy silo — missile destroyed & counter reset!",
					"SABOTAGE ALERT! Dr. David Evans hacked your missile silo — virus destroyed missile & reset timer!",
					"iceblast.wav");
			}
			else
			{
				// 35% FIREWALL HELD OUTCOME
				NotifyTeams(world, caster, victimOwner,
					"Hack attempt blocked by enemy missile silo firewall.",
					"CYBER ALERT: Enemy hack attempt on your missile silo was blocked by firewall!",
					"tesla1.aud");
			}
		}

		sealed class SelectNuclearSiloTarget : OrderGenerator
		{
			readonly SupportPowerManager manager;
			readonly string orderKey;
			readonly string cursor;
			readonly MouseButton expectedButton;
			readonly WDist snapRadius;

			public SelectNuclearSiloTarget(string order, SupportPowerManager manager, string cursor, MouseButton button, WDist snapRadius)
			{
				if (Game.Settings.Game.UseClassicMouseStyle)
					manager.Self.World.Selection.Clear();

				this.manager = manager;
				orderKey = order;
				this.cursor = cursor;
				expectedButton = button;
				this.snapRadius = snapRadius;
			}

			protected override IEnumerable<Order> OrderInner(World world, CPos cell, int2 worldPixel, MouseInput mi)
			{
				if (mi.Button != expectedButton)
				{
					world.CancelInputMode();
					yield break;
				}

				if (!world.Map.Contains(cell))
					yield break;

				var silo = FindEnemyNukeSilo(world, manager.Self.Owner, world.Map.CenterOfCell(cell), snapRadius, requireExplored: true);
				if (silo == null)
					yield break;

				world.CancelInputMode();
				yield return new Order(orderKey, manager.Self, Target.FromCell(world, silo.Location), false) { SuppressVisualFeedback = true };
			}

			protected override void Tick(World world)
			{
				if (!manager.Powers.TryGetValue(orderKey, out var p) || !p.Active || !p.Ready)
					world.CancelInputMode();
			}

			protected override IEnumerable<IRenderable> Render(WorldRenderer wr, World world) { yield break; }
			protected override IEnumerable<IRenderable> RenderAboveShroud(WorldRenderer wr, World world) { yield break; }
			protected override IEnumerable<IRenderable> RenderAnnotations(WorldRenderer wr, World world) { yield break; }

			protected override string GetCursor(World world, CPos cell, int2 worldPixel, MouseInput mi)
			{
				if (!world.Map.Contains(cell))
					return "generic-blocked";

				var silo = FindEnemyNukeSilo(world, manager.Self.Owner, world.Map.CenterOfCell(cell), snapRadius, requireExplored: true);
				return silo != null ? cursor : "generic-blocked";
			}
		}
	}

	// =========================================================================
	// 3k. MegaMechWeaponCycler: Rotates Dr. Archer's Mega-Mech through its
	//     3 signature weapon phases: Missiles -> Flame -> Blinding Chemicals!
	// =========================================================================
	[Desc("Cycles an actor's active weapon condition across Missiles, Flame, and Chemicals after each salvo.")]
	public class MegaMechWeaponCyclerInfo : TraitInfo
	{
		[GrantedConditionReference]
		public readonly string MissilesCondition = "megamech-missiles";

		[GrantedConditionReference]
		public readonly string FlameCondition = "megamech-flame";

		[GrantedConditionReference]
		public readonly string ChemCondition = "megamech-chem";

		[Desc("Shots fired in Missile phase before rotating to Flame.")]
		public readonly int MissileShots = 4;

		[Desc("Shots fired in Flame phase before rotating to Chemicals.")]
		public readonly int FlameShots = 4;

		[Desc("Shots fired in Chemical phase before rotating back to Missiles.")]
		public readonly int ChemShots = 2;

		[Desc("Fallback idle ticks in Flame/Chem phase before rotating back to Missiles (e.g. if target moves out of close range).")]
		public readonly int PhaseTimeoutTicks = 75;

		public override object Create(ActorInitializer init) { return new MegaMechWeaponCycler(init.Self, this); }
	}

	public class MegaMechWeaponCycler : INotifyCreated, INotifyAttack, ITick, ISync
	{
		readonly Actor self;
		readonly MegaMechWeaponCyclerInfo info;

		[Sync]
		int phase; // 0 = missiles, 1 = flame, 2 = chem

		[Sync]
		int shotsInPhase;

		[Sync]
		int ticksSinceShot;

		int activeToken = Actor.InvalidConditionToken;

		public MegaMechWeaponCycler(Actor self, MegaMechWeaponCyclerInfo info)
		{
			this.self = self;
			this.info = info;
		}

		public int CurrentPhase => phase;

		void INotifyCreated.Created(Actor self)
		{
			ApplyPhaseCondition(0);
		}

		void ApplyPhaseCondition(int newPhase)
		{
			phase = newPhase % 3;
			shotsInPhase = 0;
			ticksSinceShot = 0;

			if (activeToken != Actor.InvalidConditionToken)
				activeToken = self.RevokeCondition(activeToken);

			var cond = phase == 0 ? info.MissilesCondition : (phase == 1 ? info.FlameCondition : info.ChemCondition);
			if (!string.IsNullOrEmpty(cond))
				activeToken = self.GrantCondition(cond);
		}

		void INotifyAttack.PreparingAttack(Actor self, in Target target, Armament a, Barrel barrel) { }

		void INotifyAttack.Attacking(Actor self, in Target target, Armament a, Barrel barrel)
		{
			ticksSinceShot = 0;
			shotsInPhase++;

			var limit = phase == 0 ? info.MissileShots : (phase == 1 ? info.FlameShots : info.ChemShots);
			if (shotsInPhase >= limit)
				ApplyPhaseCondition((phase + 1) % 3);
		}

		void ITick.Tick(Actor self)
		{
			if (self.IsDead || !self.IsInWorld)
				return;

			// If in close-range Flame or Chem phase and haven't fired for PhaseTimeoutTicks, rotate back to long-range Missiles
			if (phase != 0)
			{
				ticksSinceShot++;
				if (ticksSinceShot >= info.PhaseTimeoutTicks)
					ApplyPhaseCondition(0);
			}
		}
	}

	// =========================================================================
	// 3l. KangarooLeap: Lets Australia's Genetically Modified Super Kangaroo
	//     leap over walls, cliffs, and rivers, landing with a seismic stomp!
	// =========================================================================
	[Desc("Allows the Super Kangaroo to perform a parabolic leap over walls and rivers with a landing shockwave.")]
	public class KangarooLeapInfo : TraitInfo, Requires<MobileInfo>
	{
		[Desc("Maximum leap distance.")]
		public readonly WDist LeapRange = WDist.FromCells(6);

		[Desc("Flight duration in ticks (20 = 0.8s).")]
		public readonly int LeapDuration = 20;

		[Desc("Peak jump height in world units.")]
		public readonly int PeakAltitude = 2048;

		[Desc("Cooldown in ticks between leaps (150 = 6s).")]
		public readonly int CooldownTicks = 150;

		[Desc("Reduced cooldown in ticks when Lexie is inside the pouch (85 = 3.4s).")]
		public readonly int LexieCooldownTicks = 85;

		[GrantedConditionReference]
		[Desc("Condition granted while airborne mid-leap.")]
		public readonly string LeapingCondition = "kangaroo-leaping";

		[WeaponReference]
		[Desc("Shockwave weapon detonated on landing.")]
		public readonly string ImpactWeapon = "KangarooStomp";

		[Desc("Sound played on takeoff.")]
		public readonly string LeapSound = "appear1.aud";

		[Desc("Sound played on landing.")]
		public readonly string LandSound = "kaboom12.aud";

		[VoiceReference]
		public readonly string Voice = "Move";

		public override object Create(ActorInitializer init) { return new KangarooLeap(init.Self, this); }
	}

	public class KangarooLeap : IIssueOrder, IResolveOrder, ITick, INotifyCreated, IOrderVoice, ISync
	{
		readonly Actor self;
		readonly KangarooLeapInfo info;
		Mobile mobile;
		Cargo cargo;

		[Sync]
		bool leaping;

		[Sync]
		int leapTick;

		[Sync]
		int cooldown;

		[Sync]
		WPos startPos;

		[Sync]
		WPos endPos;

		[Sync]
		CPos destCell;

		int leapToken = Actor.InvalidConditionToken;

		public KangarooLeap(Actor self, KangarooLeapInfo info)
		{
			this.self = self;
			this.info = info;
		}

		public bool IsLeaping => leaping;
		public bool IsReady => !leaping && cooldown <= 0;

		void INotifyCreated.Created(Actor self)
		{
			mobile = self.Trait<Mobile>();
			cargo = self.TraitOrDefault<Cargo>();
		}

		bool HasLexieInPouch()
		{
			return cargo != null && cargo.Passengers.Any(p => p.Info.Name == "lexie");
		}

		bool CanLeapTo(CPos cell)
		{
			if (!self.World.Map.Contains(cell))
				return false;

			var targetPos = self.World.Map.CenterOfCell(cell);
			var distSq = (targetPos - self.CenterPosition).HorizontalLengthSquared;
			var maxSq = (long)info.LeapRange.Length * info.LeapRange.Length;
			if (distSq < 1024L * 1024L || distSq > maxSq)
				return false;

			return mobile.CanEnterCell(cell, self, BlockedByActor.All);
		}

		IEnumerable<IOrderTargeter> IIssueOrder.Orders
		{
			get
			{
				yield return new KangarooLeapOrderTargeter(this);
			}
		}

		Order IIssueOrder.IssueOrder(Actor self, IOrderTargeter order, in Target target, bool queued)
		{
			if (order.OrderID == "KangarooLeap")
				return new Order("KangarooLeap", self, target, queued);

			return null;
		}

		string IOrderVoice.VoicePhraseForOrder(Actor self, Order order)
		{
			return order.OrderString == "KangarooLeap" ? info.Voice : null;
		}

		void IResolveOrder.ResolveOrder(Actor self, Order order)
		{
			if (order.OrderString != "KangarooLeap" || !IsReady)
				return;

			var cell = self.World.Map.CellContaining(order.Target.CenterPosition);
			if (!CanLeapTo(cell))
				return;

			self.CancelActivity();
			leaping = true;
			leapTick = 0;
			startPos = self.CenterPosition;
			destCell = cell;
			endPos = self.World.Map.CenterOfCell(cell);

			// Face jump direction
			var delta = endPos - startPos;
			if (delta.HorizontalLengthSquared > 0)
				mobile.Facing = delta.Yaw;

			if (leapToken == Actor.InvalidConditionToken && !string.IsNullOrEmpty(info.LeapingCondition))
				leapToken = self.GrantCondition(info.LeapingCondition);

			if (!string.IsNullOrEmpty(info.LeapSound))
				Game.Sound.Play(SoundType.World, info.LeapSound, startPos);

			self.ShowTargetLines();
		}

		void ITick.Tick(Actor self)
		{
			if (self.IsDead || !self.IsInWorld)
				return;

			if (cooldown > 0)
				cooldown--;

			if (!leaping)
				return;

			leapTick++;
			var dur = Math.Max(1, info.LeapDuration);
			if (leapTick < dur)
			{
				var t = leapTick / (float)dur;
				var x = startPos.X + (int)((endPos.X - startPos.X) * t);
				var y = startPos.Y + (int)((endPos.Y - startPos.Y) * t);
				var z = (int)(4f * t * (1f - t) * info.PeakAltitude);
				mobile.SetCenterPosition(self, new WPos(x, y, z));
				return;
			}

			// Land! Verify cell is still open; fallback to nearest open cell if blocked mid-flight
			var landCell = destCell;
			if (!mobile.CanEnterCell(landCell, self, BlockedByActor.All))
			{
				for (var r = 1; r <= 3; r++)
				{
					var found = self.World.Map.FindTilesInAnnulus(destCell, r, r)
						.FirstOrDefault(c => self.World.Map.Contains(c) && mobile.CanEnterCell(c, self, BlockedByActor.All));
					if (found != default)
					{
						landCell = found;
						break;
					}
				}
			}

			leaping = false;
			cooldown = HasLexieInPouch() ? info.LexieCooldownTicks : info.CooldownTicks;
			mobile.SetPosition(self, landCell);

			if (leapToken != Actor.InvalidConditionToken)
				leapToken = self.RevokeCondition(leapToken);

			var landPos = self.World.Map.CenterOfCell(landCell);
			if (!string.IsNullOrEmpty(info.LandSound))
				Game.Sound.Play(SoundType.World, info.LandSound, landPos);

			self.World.WorldActor.TraitOrDefault<ScreenShaker>()?.AddEffect(10, landPos, 2);

			if (!string.IsNullOrEmpty(info.ImpactWeapon) && self.World.Map.Rules.Weapons.TryGetValue(info.ImpactWeapon.ToLowerInvariant(), out var weapon))
				weapon.Impact(Target.FromPos(landPos), self);
		}

		sealed class KangarooLeapOrderTargeter : IOrderTargeter
		{
			readonly KangarooLeap leap;
			public KangarooLeapOrderTargeter(KangarooLeap leap) { this.leap = leap; }
			public string OrderID => "KangarooLeap";
			public int OrderPriority => 8;
			public bool IsQueued => false;
			public bool TargetOverridesSelection(Actor self, in Target target, List<Actor> actorsAt, CPos xy, TargetModifiers modifiers) => false;

			public bool CanTarget(Actor self, in Target target, ref TargetModifiers modifiers, ref string cursor)
			{
				if (!modifiers.HasModifier(TargetModifiers.ForceMove) || !leap.IsReady)
					return false;

				var cell = self.World.Map.CellContaining(target.CenterPosition);
				if (!leap.CanLeapTo(cell))
					return false;

				cursor = "ability";
				return true;
			}
		}
	}

	// =========================================================================
	// 3m. HeroWildlifeAura: Lexie rallies nearby Australian wildlife (and
	//     also works while Lexie is riding inside the Super Kangaroo pouch!).
	// =========================================================================
	[Desc("Grants a combat rally condition to nearby allied wildlife units.")]
	public class HeroWildlifeAuraInfo : TraitInfo
	{
		[Desc("Radius to rally nearby allied wildlife.")]
		public readonly WDist Range = WDist.FromCells(6);

		[Desc("Condition granted to nearby allied wildlife.")]
		public readonly string Condition = "lexie-rally";

		[Desc("Duration granted each pulse (ticks).")]
		public readonly int Duration = 30;

		[Desc("Pulse interval in ticks.")]
		public readonly int Interval = 15;

		[ActorReference]
		[Desc("Wildlife actor types buffed by this aura.")]
		public readonly HashSet<string> AffectedActors = new() { "superroo", "emu", "saltcroc" };

		public override object Create(ActorInitializer init) { return new HeroWildlifeAura(this); }
	}

	public class HeroWildlifeAura : ITick, ISync
	{
		readonly HeroWildlifeAuraInfo info;

		[Sync]
		int ticks;

		public HeroWildlifeAura(HeroWildlifeAuraInfo info)
		{
			this.info = info;
		}

		void ITick.Tick(Actor self)
		{
			if (self.IsDead)
				return;

			// Determine origin: either Lexie's position on foot OR the transport carrying her!
			var originActor = self.IsInWorld ? self : self.TraitOrDefault<Passenger>()?.Transport;
			if (originActor == null || originActor.IsDead || !originActor.IsInWorld)
				return;

			ticks++;
			if (ticks < info.Interval)
				return;
			ticks = 0;

			var nearby = originActor.World.FindActorsInCircle(originActor.CenterPosition, info.Range)
				.Where(a => !a.IsDead && a.IsInWorld && !a.Disposed
					&& originActor.Owner.RelationshipWith(a.Owner) == PlayerRelationship.Ally
					&& info.AffectedActors.Contains(a.Info.Name.ToLowerInvariant()))
				.OrderBy(a => a.ActorID);

			foreach (var ally in nearby)
			{
				var ext = ally.TraitsImplementing<ExternalCondition>()
					.FirstOrDefault(t => t.Info.Condition == info.Condition && t.CanGrantCondition(originActor));
				if (ext != null)
					ext.GrantCondition(ally, originActor, info.Duration);
			}
		}
	}

	// =========================================================================
	// 3n. VenomPoisoned: Taipan bio-venom damage over time on biological units.
	// =========================================================================
	[Desc("Deals periodic bio-venom damage while active.")]
	public class VenomPoisonedInfo : ConditionalTraitInfo
	{
		[Desc("Ticks between venom damage pulses.")]
		public readonly int Interval = 15;

		[Desc("Damage dealt per pulse.")]
		public readonly int DamagePerPulse = 400;

		public override object Create(ActorInitializer init) { return new VenomPoisoned(this); }
	}

	public class VenomPoisoned : ConditionalTrait<VenomPoisonedInfo>, ITick, ISync
	{
		[Sync]
		int ticks;

		public VenomPoisoned(VenomPoisonedInfo info) : base(info) { }

		void ITick.Tick(Actor self)
		{
			if (IsTraitDisabled || self.IsDead || !self.IsInWorld)
				return;

			ticks++;
			if (ticks >= Info.Interval)
			{
				ticks = 0;
				self.InflictDamage(self, new Damage(Info.DamagePerPulse));
			}
		}
	}

	// =========================================================================
	// 3o. DingoFenceZap: Electrified Australian Dingo Fence zaps nearby enemy
	//     infantry and wildlife that approach the perimeter!
	// =========================================================================
	[Desc("Zaps nearby enemy infantry and wildlife approaching the electrified fence.")]
	public class DingoFenceZapInfo : TraitInfo
	{
		[Desc("Zap radius around this fence segment.")]
		public readonly WDist Range = new(1536);

		[Desc("Ticks between electric shock checks.")]
		public readonly int Interval = 20;

		[Desc("Damage dealt to zapped enemy infantry/wildlife.")]
		public readonly int ZapDamage = 1200;

		[Desc("Sound played when zapping an intruder.")]
		public readonly string ZapSound = "tesla1.aud";

		public override object Create(ActorInitializer init) { return new DingoFenceZap(this); }
	}

	public class DingoFenceZap : ITick, ISync
	{
		readonly DingoFenceZapInfo info;

		[Sync]
		int ticks;

		public DingoFenceZap(DingoFenceZapInfo info) { this.info = info; }

		void ITick.Tick(Actor self)
		{
			if (self.IsDead || !self.IsInWorld)
				return;

			ticks++;
			if (ticks < info.Interval)
				return;
			ticks = 0;

			var target = self.World.FindActorsInCircle(self.CenterPosition, info.Range)
				.Where(a => !a.IsDead && a.IsInWorld && !a.Disposed
					&& self.Owner.RelationshipWith(a.Owner) == PlayerRelationship.Enemy
					&& a.GetEnabledTargetTypes().Contains("Infantry"))
				.OrderBy(a => a.ActorID)
				.FirstOrDefault();

			if (target == null)
				return;

			target.InflictDamage(self, new Damage(info.ZapDamage));
			if (!string.IsNullOrEmpty(info.ZapSound))
				Game.Sound.Play(SoundType.World, info.ZapSound, target.CenterPosition);

			var zapPos = target.CenterPosition;
			self.World.AddFrameEndTask(w =>
			{
				w.Add(new SpriteEffect(zapPos, w, "litning", "bright", "effect"));
			});
		}
	}

	// =========================================================================
	// 3p. OutbackDustStormPower & DustStormHazard: Australia's Red Cyclone
	//     superweapon — blinds/scours enemies & buffs Australian units!
	// =========================================================================
	[Desc("Calls down an Australian Red Outback Dust Cyclone that scours & disorients enemies while buffing allies.")]
	public class OutbackDustStormPowerInfo : SupportPowerInfo
	{
		[ActorReference]
		[Desc("Storm hazard controller actor spawned at the target location.")]
		public readonly string StormActor = "camera.duststorm";

		public override object Create(ActorInitializer init) { return new OutbackDustStormPower(init.Self, this); }
	}

	public class OutbackDustStormPower : SupportPower
	{
		readonly OutbackDustStormPowerInfo stormInfo;

		public OutbackDustStormPower(Actor self, OutbackDustStormPowerInfo info) : base(self, info)
		{
			stormInfo = info;
		}

		public override void Activate(Actor self, Order order, SupportPowerManager manager)
		{
			base.Activate(self, order, manager);
			PlayLaunchSounds();

			var world = self.World;
			var targetCell = world.Map.CellContaining(order.Target.CenterPosition);
			var targetPos = world.Map.CenterOfCell(targetCell);

			world.WorldActor.TraitOrDefault<ScreenShaker>()?.AddEffect(35, targetPos, 2);
			TextNotificationsManager.AddTransientLine("OUTBACK RED CYCLONE UNLEASHED!", self.Owner);
			foreach (var p in world.Players)
				if (p != self.Owner && !p.NonCombatant)
					TextNotificationsManager.AddTransientLine("WARNING: Australian Outback Dust Cyclone incoming!", p);

			world.AddFrameEndTask(w =>
			{
				w.CreateActor(stormInfo.StormActor, new TypeDictionary
				{
					new LocationInit(targetCell),
					new OwnerInit(self.Owner)
				});
			});
		}
	}

	[Desc("Active Red Outback Dust Cyclone hazard: swirls red dust, scours/blinds enemies, buffs allied units.")]
	public class DustStormHazardInfo : TraitInfo
	{
		[Desc("Cyclone radius.")]
		public readonly WDist Range = WDist.FromCells(7);

		[Desc("Ticks between storm scour pulses.")]
		public readonly int PulseInterval = 12;

		[Desc("Sand-scouring damage dealt to enemies per pulse.")]
		public readonly int EnemyDamage = 1400;

		[Desc("Extra damage dealt to aircraft caught in the cyclone.")]
		public readonly int AircraftDamage = 2600;

		[Desc("Duration of blinding/disoriented effect applied to enemy units.")]
		public readonly int BlindDuration = 40;

		public override object Create(ActorInitializer init) { return new DustStormHazard(this); }
	}

	public class DustStormHazard : ITick, ISync
	{
		readonly DustStormHazardInfo info;

		[Sync]
		int ticks;

		public DustStormHazard(DustStormHazardInfo info) { this.info = info; }

		void ITick.Tick(Actor self)
		{
			if (self.IsDead || !self.IsInWorld)
				return;

			ticks++;

			// Spawn swirling dust effects every 4 ticks
			if (ticks % 4 == 0)
			{
				var rng = self.World.SharedRandom;
				var center = self.CenterPosition;
				var maxR = info.Range.Length;
				self.World.AddFrameEndTask(w =>
				{
					for (var i = 0; i < 4; i++)
					{
						var angle = (ticks * 17 + i * 90) % 360;
						var rad = rng.Next(maxR / 5, maxR);
						var ox = (int)(Math.Cos(angle * Math.PI / 180.0) * rad);
						var oy = (int)(Math.Sin(angle * Math.PI / 180.0) * rad);
						var oz = rng.Next(32, 320);
						w.Add(new SpriteEffect(center + new WVec(ox, oy, oz), w, "smokey", "idle", "effect"));
					}
				});
			}

			if (ticks % info.PulseInterval != 0)
				return;

			var victims = self.World.FindActorsOnCircle(self.CenterPosition, info.Range)
				.Where(a => !a.IsDead && a.IsInWorld && !a.Disposed && a != self)
				.OrderBy(a => a.ActorID)
				.ToList();

			foreach (var v in victims)
			{
				var rel = self.Owner.RelationshipWith(v.Owner);
				if (rel == PlayerRelationship.Enemy)
				{
					var isAir = v.TraitOrDefault<Aircraft>() != null;
					v.InflictDamage(self, new Damage(isAir ? info.AircraftDamage : info.EnemyDamage));

					// Disorient/blind enemy mobile units inside the blinding red dust storm
					var ext = v.TraitsImplementing<ExternalCondition>()
						.FirstOrDefault(t => t.Info.Condition == "disoriented" && t.CanGrantCondition(self));
					if (ext != null)
						ext.GrantCondition(v, self, info.BlindDuration);
				}
			}
		}
	}

	// =========================================================================
	// 3q. SabotagedBuilding & SabotageInfiltrator: Italy's Cloaked Saboteur
	//     permanently cracks & disables enemy structures without blowing them up.
	//     Cracked structures cannot be sold, repaired, captured, or built over
	//     until physically destroyed by force-fire / tanks!
	// =========================================================================
	[Desc("Allows an enemy Italian Saboteur to crack and permanently disable this building without destroying it.")]
	public class SabotagedBuildingInfo : TraitInfo
	{
		[GrantedConditionReference]
		[Desc("Permanent condition granted once sabotaged (disables selling, repairs, production, turrets, and power).")]
		public readonly string Condition = "sabotaged";

		[Desc("Sound played when this building cracks from sabotage.")]
		public readonly string SabotageSound = "kaboom1.aud";

		public override object Create(ActorInitializer init) { return new SabotagedBuilding(init.Self, this); }
	}

	public class SabotagedBuilding : INotifyCreated, ITick, IPowerModifier, IFirepowerModifier, IReloadModifier, ISync
	{
		readonly Actor self;
		readonly SabotagedBuildingInfo info;
		AttackBase[] attackBases;
		int sabotagedToken = Actor.InvalidConditionToken;

		[Sync]
		bool isSabotaged;

		[Sync]
		int smokeTicks;

		public bool IsSabotaged => isSabotaged;

		public SabotagedBuilding(Actor self, SabotagedBuildingInfo info)
		{
			this.self = self;
			this.info = info;
		}

		void INotifyCreated.Created(Actor self)
		{
			attackBases = self.TraitsImplementing<AttackBase>().ToArray();
		}

		public bool TriggerSabotage(Actor saboteur)
		{
			if (isSabotaged || self.IsDead || !self.IsInWorld || self.Disposed)
				return false;

			isSabotaged = true;
			smokeTicks = 0;

			if (sabotagedToken == Actor.InvalidConditionToken && !string.IsNullOrEmpty(info.Condition))
				sabotagedToken = self.GrantCondition(info.Condition);

			self.CancelActivity();
			if (attackBases != null)
				foreach (var ab in attackBases)
					ab.OnStopOrder(self);

			self.Owner?.PlayerActor?.TraitOrDefault<PowerManager>()?.UpdateActor(self);

			// Cancel any active building repairs
			var repair = self.TraitOrDefault<RepairableBuilding>();
			if (repair != null)
				repair.Repairers.Clear();

			var pos = self.CenterPosition;
			if (!string.IsNullOrEmpty(info.SabotageSound))
				Game.Sound.Play(SoundType.World, info.SabotageSound, pos);

			self.World.WorldActor.TraitOrDefault<ScreenShaker>()?.AddEffect(8, pos, 1);
			self.World.AddFrameEndTask(w =>
			{
				w.Add(new SpriteEffect(pos + new WVec(0, 0, 128), w, "smokey", "idle", "effect"));
				w.Add(new SpriteEffect(pos + new WVec(256, -128, 96), w, "smokey", "idle", "effect"));
			});

			if (saboteur != null)
				TextNotificationsManager.AddTransientLine("SABOTAGE SUCCESSFUL! Enemy structure cracked & permanently disabled!", saboteur.Owner);

			TextNotificationsManager.AddTransientLine("WARNING: Italian Saboteur cracked our building! Destroy it with force-fire to clear the ground!", self.Owner);
			return true;
		}

		int IPowerModifier.GetPowerModifier() => isSabotaged ? 0 : 100;

		int IFirepowerModifier.GetFirepowerModifier() => isSabotaged ? 0 : 100;

		int IReloadModifier.GetReloadModifier() => isSabotaged ? 10000 : 100;

		void ITick.Tick(Actor self)
		{
			if (!isSabotaged || self.IsDead || !self.IsInWorld)
				return;

			if (attackBases != null)
				foreach (var ab in attackBases)
					ab.OnStopOrder(self);

			smokeTicks++;
			if (smokeTicks >= 45)
			{
				smokeTicks = 0;
				var pos = self.CenterPosition + new WVec(0, 0, 160);
				self.World.AddFrameEndTask(w => w.Add(new SpriteEffect(pos, w, "smokey", "idle", "effect")));
			}
		}
	}

	[Desc("Allows Italy's Cloaked Saboteur to infiltrate and permanently crack/disable enemy structures.")]
	public class SabotageInfiltratorInfo : TraitInfo, Requires<MobileInfo>
	{
		[Desc("Sound played when planting structural sabotage charges.")]
		public readonly string PlantSound = "kaboom1.aud";

		[VoiceReference]
		public readonly string Voice = "Action";

		public override object Create(ActorInitializer init) { return new SabotageInfiltrator(this); }
	}

	public class SabotageInfiltrator : IIssueOrder, IResolveOrder, IOrderVoice
	{
		readonly SabotageInfiltratorInfo info;

		public SabotageInfiltrator(SabotageInfiltratorInfo info)
		{
			this.info = info;
		}

		bool CanSabotage(Actor self, Actor target)
		{
			if (target == null || target.IsDead || !target.IsInWorld || target.Disposed)
				return false;

			if (self.Owner.RelationshipWith(target.Owner) != PlayerRelationship.Enemy)
				return false;

			var sab = target.TraitOrDefault<SabotagedBuilding>();
			return sab != null && !sab.IsSabotaged;
		}

		IEnumerable<IOrderTargeter> IIssueOrder.Orders
		{
			get
			{
				yield return new SabotageOrderTargeter(this);
			}
		}

		Order IIssueOrder.IssueOrder(Actor self, IOrderTargeter order, in Target target, bool queued)
		{
			if (order.OrderID == "SabotageBuilding")
				return new Order("SabotageBuilding", self, target, queued);

			return null;
		}

		string IOrderVoice.VoicePhraseForOrder(Actor self, Order order)
		{
			return order.OrderString == "SabotageBuilding" ? info.Voice : null;
		}

		void IResolveOrder.ResolveOrder(Actor self, Order order)
		{
			if (order.OrderString != "SabotageBuilding" || order.Target.Type != TargetType.Actor)
				return;

			if (!CanSabotage(self, order.Target.Actor))
				return;

			self.QueueActivity(order.Queued, new SabotageBuildingActivity(self, order.Target.Actor, info));
			self.ShowTargetLines();
		}

		sealed class SabotageOrderTargeter : IOrderTargeter
		{
			readonly SabotageInfiltrator infiltrator;
			public SabotageOrderTargeter(SabotageInfiltrator infiltrator) { this.infiltrator = infiltrator; }
			public string OrderID => "SabotageBuilding";
			public int OrderPriority => 12;
			public bool IsQueued => false;
			public bool TargetOverridesSelection(Actor self, in Target target, List<Actor> actorsAt, CPos xy, TargetModifiers modifiers) => true;

			public bool CanTarget(Actor self, in Target target, ref TargetModifiers modifiers, ref string cursor)
			{
				if (target.Type != TargetType.Actor || !infiltrator.CanSabotage(self, target.Actor))
					return false;

				cursor = "c4";
				return true;
			}
		}
	}

	public class SabotageBuildingActivity : Activity
	{
		readonly Actor target;
		readonly SabotageInfiltratorInfo info;
		bool moved;

		public SabotageBuildingActivity(Actor self, Actor target, SabotageInfiltratorInfo info)
		{
			this.target = target;
			this.info = info;
		}

		public override bool Tick(Actor self)
		{
			if (IsCanceling || self.IsDead || !self.IsInWorld)
				return true;

			if (target == null || target.IsDead || !target.IsInWorld || target.Disposed)
				return true;

			var sab = target.TraitOrDefault<SabotagedBuilding>();
			if (sab == null || sab.IsSabotaged)
				return true;

			// Check if adjacent to any cell of the target building footprint
			var near = false;
			foreach (var cell in target.OccupiesSpace.OccupiedCells())
			{
				if ((cell.Cell - self.Location).LengthSquared <= 2)
				{
					near = true;
					break;
				}
			}

			if (!near)
			{
				if (!moved)
				{
					moved = true;
					QueueChild(new MoveAdjacentTo(self, Target.FromActor(target)));
				}

				if (ChildActivity != null)
				{
					TickChild(self);
					return false;
				}

				// Fallback distance check for large footprints
				var distSq = (target.CenterPosition - self.CenterPosition).HorizontalLengthSquared;
				if (distSq > 3072L * 3072L)
					return true;
			}

			// Crack and permanently disable the building, consuming the Saboteur
			if (sab.TriggerSabotage(self))
			{
				self.World.AddFrameEndTask(w =>
				{
					if (!self.IsDead && !self.Disposed)
						self.Dispose();
				});
			}

			return true;
		}
	}

	// =========================================================================
	// 3r. SpiderWalkSound: Plays the Giant Spider Walker's mechanical
	//     "SHUMP-SHUMP" stomping sound while marching!
	// =========================================================================
	[Desc("Plays a periodic heavy mechanical stomping sound while this walker is moving.")]
	public class SpiderWalkSoundInfo : TraitInfo, Requires<MobileInfo>
	{
		[Desc("WAV sound file for the heavy mechanical SHUMP-SHUMP stride.")]
		public readonly string Sound = "spiderwalk.wav";

		[Desc("Ticks between walk stomps while moving (22 = ~0.88s).")]
		public readonly int Interval = 22;

		public override object Create(ActorInitializer init) { return new SpiderWalkSound(init.Self, this); }
	}

	public class SpiderWalkSound : ITick
	{
		readonly SpiderWalkSoundInfo info;
		WPos lastPos;
		bool hasPos;
		int ticks;

		public SpiderWalkSound(Actor self, SpiderWalkSoundInfo info)
		{
			this.info = info;
		}

		void ITick.Tick(Actor self)
		{
			if (self.IsDead || !self.IsInWorld)
				return;

			var pos = self.CenterPosition;
			var moving = hasPos && (pos - lastPos).HorizontalLengthSquared > 0;
			lastPos = pos;
			hasPos = true;

			if (!moving)
			{
				if (ticks > info.Interval / 2)
					ticks = info.Interval / 2;
				return;
			}

			ticks++;
			if (ticks >= info.Interval)
			{
				ticks = 0;
				if (!string.IsNullOrEmpty(info.Sound))
					Game.Sound.Play(SoundType.World, info.Sound, pos);
			}
		}
	}

	// =========================================================================
	// 3s. SmokeScreenDefense: Italy's Imperial Ore Convoy automatically pops
	//     defensive smoke when taking enemy fire, reducing incoming damage!
	// =========================================================================
	[Desc("Automatically deploys a defensive smoke screen condition when damaged, with a cooldown.")]
	public class SmokeScreenDefenseInfo : TraitInfo
	{
		[GrantedConditionReference]
		public readonly string Condition = "smoke-defense";

		[Desc("Duration of the smoke screen defense in ticks (100 = 4s).")]
		public readonly int Duration = 100;

		[Desc("Cooldown between smoke discharges in ticks (300 = 12s).")]
		public readonly int Cooldown = 300;

		public override object Create(ActorInitializer init) { return new SmokeScreenDefense(this); }
	}

	public class SmokeScreenDefense : INotifyDamage, ITick, ISync
	{
		readonly SmokeScreenDefenseInfo info;
		int token = Actor.InvalidConditionToken;

		[Sync]
		int activeTicks;

		[Sync]
		int cooldownTicks;

		public SmokeScreenDefense(SmokeScreenDefenseInfo info) { this.info = info; }

		void INotifyDamage.Damaged(Actor self, AttackInfo e)
		{
			if (e.Damage.Value <= 0 || e.Attacker == null || e.Attacker == self)
				return;

			if (cooldownTicks > 0 || activeTicks > 0 || self.IsDead || !self.IsInWorld)
				return;

			activeTicks = info.Duration;
			cooldownTicks = info.Cooldown;
			if (token == Actor.InvalidConditionToken && !string.IsNullOrEmpty(info.Condition))
				token = self.GrantCondition(info.Condition);

			var pos = self.CenterPosition;
			self.World.AddFrameEndTask(w => w.Add(new SpriteEffect(pos, w, "smokey", "idle", "effect")));
		}

		void ITick.Tick(Actor self)
		{
			if (self.IsDead || !self.IsInWorld)
				return;

			if (cooldownTicks > 0)
				cooldownTicks--;

			if (activeTicks > 0)
			{
				if (activeTicks % 10 == 0)
				{
					var pos = self.CenterPosition;
					self.World.AddFrameEndTask(w => w.Add(new SpriteEffect(pos, w, "smokey", "idle", "effect")));
				}

				if (--activeTicks <= 0 && token != Actor.InvalidConditionToken)
					token = self.RevokeCondition(token);
			}
		}
	}

	// =========================================================================
	// 3t. ImperialAura: Emperor Annabella inspires nearby allied troops & armor!
	// =========================================================================
	[Desc("Grants an Imperial command aura to nearby allied Italian/Axis units (works on foot or in a transport).")]
	public class ImperialAuraInfo : TraitInfo
	{
		public readonly WDist Range = WDist.FromCells(6);
		public readonly string Condition = "imperial-aura";
		public readonly int Duration = 30;
		public readonly int Interval = 15;

		public override object Create(ActorInitializer init) { return new ImperialAura(this); }
	}

	public class ImperialAura : ITick, ISync
	{
		readonly ImperialAuraInfo info;

		[Sync]
		int ticks;

		public ImperialAura(ImperialAuraInfo info) { this.info = info; }

		void ITick.Tick(Actor self)
		{
			if (self.IsDead)
				return;

			var origin = self.IsInWorld ? self : self.TraitOrDefault<Passenger>()?.Transport;
			if (origin == null || origin.IsDead || !origin.IsInWorld)
				return;

			if (++ticks < info.Interval)
				return;
			ticks = 0;

			var nearby = origin.World.FindActorsInCircle(origin.CenterPosition, info.Range)
				.Where(a => !a.IsDead && a.IsInWorld && !a.Disposed && a != self
					&& origin.Owner.RelationshipWith(a.Owner) == PlayerRelationship.Ally)
				.OrderBy(a => a.ActorID);

			foreach (var ally in nearby)
			{
				var ext = ally.TraitsImplementing<ExternalCondition>()
					.FirstOrDefault(t => t.Info.Condition == info.Condition && t.CanGrantCondition(origin));
				if (ext != null)
					ext.GrantCondition(ally, origin, info.Duration);
			}
		}
	}

	// =========================================================================
	// 3u. VolcanicEruptionPower & VolcanicHazard: Italy's Vesuvius Thermal Silo
	//     superweapon — erupts molten magma that shatters structures, melts
	//     Canadian Ice Walls & frozen units, and leaves a 10s lava hazard!
	// =========================================================================
	[Desc("Unleashes a volcanic magma fissure eruption from Italy's Vesuvius Thermal Silo.")]
	public class VolcanicEruptionPowerInfo : SupportPowerInfo
	{
		[ActorReference]
		public readonly string HazardActor = "camera.volcano";

		[WeaponReference]
		public readonly string EruptionWeapon = "VesuviusEruption";

		public override object Create(ActorInitializer init) { return new VolcanicEruptionPower(init.Self, this); }
	}

	public class VolcanicEruptionPower : SupportPower
	{
		readonly VolcanicEruptionPowerInfo vInfo;

		public VolcanicEruptionPower(Actor self, VolcanicEruptionPowerInfo info) : base(self, info)
		{
			vInfo = info;
		}

		public override void Activate(Actor self, Order order, SupportPowerManager manager)
		{
			base.Activate(self, order, manager);
			PlayLaunchSounds();

			var world = self.World;
			var targetCell = world.Map.CellContaining(order.Target.CenterPosition);
			var targetPos = world.Map.CenterOfCell(targetCell);

			world.WorldActor.TraitOrDefault<ScreenShaker>()?.AddEffect(40, targetPos, 4);
			Game.Sound.Play(SoundType.World, "kaboom22.aud", targetPos);

			TextNotificationsManager.AddTransientLine("VESUVIUS MAGMA FISSURE ERUPTION TRIGGERED!", self.Owner);
			foreach (var p in world.Players)
				if (p != self.Owner && !p.NonCombatant)
					TextNotificationsManager.AddTransientLine("WARNING: Italian Vesuvius Thermal Eruption detected!", p);

			if (!string.IsNullOrEmpty(vInfo.EruptionWeapon) && world.Map.Rules.Weapons.TryGetValue(vInfo.EruptionWeapon.ToLowerInvariant(), out var weapon))
				weapon.Impact(Target.FromPos(targetPos), self);

			world.AddFrameEndTask(w =>
			{
				w.CreateActor(vInfo.HazardActor, new TypeDictionary
				{
					new LocationInit(targetCell),
					new OwnerInit(self.Owner)
				});
			});
		}
	}

	[Desc("Active volcanic magma fissure hazard: burns enemies, melts Ice Walls, and instantly thaws frozen allies.")]
	public class VolcanicHazardInfo : TraitInfo
	{
		public readonly WDist Range = WDist.FromCells(6);
		public readonly int PulseInterval = 15;
		public readonly int BurnDamage = 2600;
		public readonly int BuildingDamage = 4200;

		public override object Create(ActorInitializer init) { return new VolcanicHazard(this); }
	}

	public class VolcanicHazard : ITick, ISync
	{
		readonly VolcanicHazardInfo info;

		[Sync]
		int ticks;

		public VolcanicHazard(VolcanicHazardInfo info) { this.info = info; }

		void ITick.Tick(Actor self)
		{
			if (self.IsDead || !self.IsInWorld)
				return;

			ticks++;

			// Spawn glowing lava bursts & smoke every 6 ticks
			if (ticks % 6 == 0)
			{
				var rng = self.World.SharedRandom;
				var center = self.CenterPosition;
				var maxR = info.Range.Length;
				self.World.AddFrameEndTask(w =>
				{
					for (var i = 0; i < 3; i++)
					{
						var angle = (ticks * 29 + i * 120) % 360;
						var rad = rng.Next(maxR / 6, maxR);
						var ox = (int)(Math.Cos(angle * Math.PI / 180.0) * rad);
						var oy = (int)(Math.Sin(angle * Math.PI / 180.0) * rad);
						var p = center + new WVec(ox, oy, 32);
						w.Add(new SpriteEffect(p, w, "explosion", i == 0 ? "napalm" : "large_explosion", "effect"));
					}
				});
			}

			if (ticks % info.PulseInterval != 0)
				return;

			var actors = self.World.FindActorsOnCircle(self.CenterPosition, info.Range)
				.Where(a => !a.IsDead && a.IsInWorld && !a.Disposed && a != self)
				.OrderBy(a => a.ActorID)
				.ToList();

			foreach (var a in actors)
			{
				// Instantly thaw any frozen actor (friend or foe) caught in volcanic heat
				a.TraitOrDefault<CryoFrozen>()?.ForceThaw(self.World, 600);

				var rel = self.Owner.RelationshipWith(a.Owner);
				if (rel == PlayerRelationship.Enemy)
				{
					// Instantly melt Canadian Ice Walls!
					if (a.Info.Name == "icewall")
					{
						a.Kill(self);
						continue;
					}

					var isBuilding = a.Info.HasTraitInfo<BuildingInfo>();
					a.InflictDamage(self, new Damage(isBuilding ? info.BuildingDamage : info.BurnDamage));
				}
			}
		}
	}
}

namespace OpenRA.Mods.Ratc.Warheads
{
	using OpenRA.Mods.Ratc.Traits;

	// =========================================================================
	// 4a. CryoFreezeWarhead: HitShape-aware area freeze (reaches large 3x3
	//     buildings reliably on Ice ICBM impacts!)
	// =========================================================================
	[Desc("Grants a freeze condition to all valid actors whose HitShape touches the impact radius.")]
	public class CryoFreezeWarhead : Warhead
	{
		[Desc("Condition to grant (must match ExternalCondition on target).")]
		public readonly string Condition = "frozen";

		[Desc("Duration in ticks (1125 = 45 seconds).")]
		public readonly int Duration = 1125;

		[Desc("Splash radius to freeze units and buildings.")]
		public readonly WDist Range = WDist.FromCells(9);

		public override void DoImpact(in Target target, WarheadArgs args)
		{
			var firedBy = args.SourceActor;
			if (firedBy == null || target.Type == TargetType.Invalid)
				return;

			var world = firedBy.World;
			var pos = target.CenterPosition;

			var actors = world.FindActorsOnCircle(pos, Range)
				.Where(a => !a.IsDead && a.IsInWorld && !a.Disposed)
				.OrderBy(a => a.ActorID)
				.ToList();

			foreach (var a in actors)
			{
				if (!IsValidAgainst(a, firedBy))
					continue;

				a.TraitsImplementing<ExternalCondition>()
					.FirstOrDefault(t => t.Info.Condition == Condition && t.CanGrantCondition(firedBy))
					?.GrantCondition(a, firedBy, Duration);
			}
		}
	}

	// =========================================================================
	// 4. CryoShatterDamageWarhead: Bonus shatter damage vs frozen targets
	// =========================================================================
	[Desc("SpreadDamage warhead that inflicts bonus shatter damage to actors currently frozen by CryoFrozen.")]
	public class CryoShatterDamageWarhead : SpreadDamageWarhead
	{
		[Desc("Percentage damage multiplier applied when the target is frozen (200 = double damage).")]
		public readonly int FrozenMultiplier = 200;

		[Desc("Optional explosion image played when shattering a frozen target.")]
		public readonly string ShatterImage = "explosion";

		[Desc("Optional explosion sequence played when shattering a frozen target.")]
		public readonly string ShatterSequence = "ice_burst";

		[Desc("Optional sound played when shattering a frozen target.")]
		public readonly string ShatterSound = "iceblast.wav";

		protected override void InflictDamage(Actor victim, Actor firedBy, HitShape shape, WarheadArgs args)
		{
			var isFrozen = victim.TraitsImplementing<CryoFrozen>().Any(t => !t.IsTraitDisabled);
			var mods = args.DamageModifiers.Append(DamageVersus(victim, shape, args));
			if (isFrozen)
			{
				mods = mods.Append(FrozenMultiplier);
				var vpos = victim.CenterPosition;
				if (!string.IsNullOrEmpty(ShatterImage) && !string.IsNullOrEmpty(ShatterSequence))
					victim.World.AddFrameEndTask(w => w.Add(new SpriteEffect(vpos, w, ShatterImage, ShatterSequence, "effect")));
				if (!string.IsNullOrEmpty(ShatterSound))
					Game.Sound.Play(SoundType.World, ShatterSound, vpos);
			}

			var damage = OpenRA.Mods.Common.Util.ApplyPercentageModifiers(Damage, mods);
			victim.InflictDamage(firedBy, new Damage(damage, DamageTypes));
		}
	}

	// =========================================================================
	// 5. AuroraChainWarhead: Chains shimmering Aurora prism beams to nearby foes
	// =========================================================================
	[Desc("Chains secondary prism beams from the impact position to nearby enemy actors.")]
	public class AuroraChainWarhead : DamageWarhead
	{
		[Desc("Maximum number of nearby enemy targets to chain beams to.")]
		public readonly int MaxBounces = 3;

		[Desc("Search radius around impact point to chain secondary beams.")]
		public readonly WDist ChainRange = WDist.FromCells(4);

		[Desc("Primary core color of the chained aurora beam.")]
		public readonly Color BeamColor = Color.FromArgb(255, 80, 255, 190);

		[Desc("Outer glow color of the chained aurora beam.")]
		public readonly Color GlowColor = Color.FromArgb(160, 170, 80, 255);

		[Desc("Core beam width.")]
		public readonly WDist BeamWidth = new(40);

		[Desc("Outer glow beam width.")]
		public readonly WDist GlowWidth = new(96);

		[Desc("Duration in ticks of the chained aurora beam visual.")]
		public readonly int BeamDuration = 12;

		protected override void DoImpact(WPos pos, Actor firedBy, WarheadArgs args)
		{
			if (firedBy == null || firedBy.Disposed)
				return;

			var world = firedBy.World;
			var candidates = world.FindActorsOnCircle(pos, ChainRange)
				.Where(a => !a.IsDead && a.IsInWorld && IsValidAgainst(a, firedBy))
				.Select(a => new { Actor = a, DistSq = (a.CenterPosition - pos).HorizontalLengthSquared })
				.OrderBy(x => x.DistSq)
				.ToList();

			// Skip the primary struck actor (closest within ~0.5 cells of impact) so beams visibly split outward
			var bounces = 0;
			foreach (var c in candidates)
			{
				if (c.DistSq < 384L * 384L)
					continue;

				var victim = c.Actor;
				var shape = (HitShape)victim.EnabledTargetablePositions.MinByOrDefault(t =>
					t is HitShape h ? h.DistanceFromEdge(victim, pos) : WDist.MaxValue);
				if (shape == null)
					continue;

				InflictDamage(victim, firedBy, shape, args);

				var beamStart = pos;
				var beamEnd = victim.CenterPosition;
				world.AddFrameEndTask(w => w.Add(new AuroraBeamEffect(
					beamStart, beamEnd, BeamDuration, BeamWidth, BeamColor, GlowWidth, GlowColor)));

				if (++bounces >= MaxBounces)
					break;
			}
		}
	}

	public class AuroraBeamEffect : IEffect
	{
		readonly WPos source;
		readonly WPos target;
		readonly int duration;
		readonly WDist width;
		readonly Color color;
		readonly WDist glowWidth;
		readonly Color glowColor;
		int ticks;

		public AuroraBeamEffect(WPos source, WPos target, int duration, WDist width, Color color, WDist glowWidth, Color glowColor)
		{
			this.source = source;
			this.target = target;
			this.duration = Math.Max(1, duration);
			this.width = width;
			this.color = color;
			this.glowWidth = glowWidth;
			this.glowColor = glowColor;
		}

		public void Tick(World world)
		{
			if (++ticks >= duration)
				world.AddFrameEndTask(w => w.Remove(this));
		}

		public IEnumerable<IRenderable> Render(WorldRenderer wr)
		{
			if (wr.World.FogObscures(source) && wr.World.FogObscures(target))
				yield break;

			var remain = Math.Max(0, duration - ticks);
			var c1 = Color.FromArgb(remain * color.A / duration, color);
			var c2 = Color.FromArgb(remain * glowColor.A / duration, glowColor);

			yield return new BeamRenderable(source, 2047, target - source, BeamRenderableShape.Cylindrical, width, c1);
			yield return new BeamRenderable(source, 2046, target - source, BeamRenderableShape.Cylindrical, glowWidth, c2);
		}
	}

	// =========================================================================
	// 6. BelugaDisruptWarhead: Permanently slows contacted sea unit by 50% (stacks!)
	// =========================================================================
	[Desc("Permanently reduces the speed of the contacted enemy sea unit by 50% (stacking on each hit).")]
	public class BelugaDisruptWarhead : Warhead
	{
		[Desc("Search radius around ram point to apply permanent speed disruption.")]
		public readonly WDist Range = new(1792);

		[Desc("Maximum number of sea units disrupted per single Beluga ram (1 = single-target contact).")]
		public readonly int MaxTargets = 1;

		public override void DoImpact(in Target target, WarheadArgs args)
		{
			var firedBy = args.SourceActor;
			if (firedBy == null)
				return;

			// Strict single-unit contact: if we directly hit a target actor with BelugaDisrupted, affect ONLY that actor!
			if (target.Type == TargetType.Actor && target.Actor != firedBy && !target.Actor.IsDead && target.Actor.IsInWorld && IsValidAgainst(target.Actor, firedBy))
			{
				var direct = target.Actor.TraitOrDefault<BelugaDisrupted>();
				if (direct != null)
				{
					direct.ApplyHit();
					return;
				}
			}

			var world = firedBy.World;
			var pos = target.Type != TargetType.Invalid ? target.CenterPosition : firedBy.CenterPosition;

			var victims = world.FindActorsOnCircle(pos, Range)
				.Where(a => a != firedBy && !a.IsDead && a.IsInWorld && IsValidAgainst(a, firedBy))
				.Select(a => new { Actor = a, Trait = a.TraitOrDefault<BelugaDisrupted>(), DistSq = (a.CenterPosition - pos).HorizontalLengthSquared })
				.Where(x => x.Trait != null)
				.OrderBy(x => x.DistSq)
				.Take(MaxTargets)
				.ToList();

			foreach (var v in victims)
				v.Trait.ApplyHit();
		}
	}

	// =========================================================================
	// 7. PropagandaLeafletWarhead: Converts 25-35% of human infantry to neutral
	//    peaceful civilians & gives 50% of armored units 60s Moral Distress!
	// =========================================================================
	[Desc("Propaganda leaflets: 30% chance to convert enemy human infantry into peaceful neutral civilians, 50% chance to inflict 60s uncontrollable Moral Distress on enemy armored vehicles.")]
	public class PropagandaLeafletWarhead : Warhead
	{
		sealed class RollStamp
		{
			public int Tick;
		}

		static readonly ConditionalWeakTable<Actor, RollStamp> LastRollTicks = new();
		static readonly ConditionalWeakTable<World, Dictionary<Player, int>> LastLoyalistSortieTicks = new();

		[Desc("Radius of each leaflet drop burst.")]
		public readonly WDist Range = new(3840);

		[Desc("Percentage chance (0-100) per sortie for ONE hit enemy unit (infantry or armor) to defect into a commandable Japanese loyalist.")]
		public readonly int LoyalistDefectChance = 50;

		[Desc("Ticks separating distinct propaganda sorties per player so a 3-plane pass rolls at most 1 loyalist defection.")]
		public readonly int LoyalistSortieCooldown = 250;

		[Desc("Actor names excluded from Japanese loyalist defection.")]
		public readonly HashSet<string> LoyalistExcludedActors = new() { "mcv", "driller" };

		[Desc("Percentage chance (0-100) for human infantry to peacefully defect to civilian status.")]
		public readonly int HumanConvertChance = 22;

		[Desc("Percentage chance (0-100) for armored units to enter uncontrollable Moral Distress.")]
		public readonly int VehicleDistressChance = 38;

		[Desc("Duration in ticks for Moral Distress (1500 = 60 seconds at 25 ticks/sec).")]
		public readonly int DistressDuration = 1500;

		[Desc("ExternalCondition name granted for Moral Distress.")]
		public readonly string DistressCondition = "moral-distress";

		[Desc("Civilian actor types spawned when soldiers return to civilian life.")]
		public readonly string[] CivilianActors = { "c1", "c2", "c3", "c4", "c5" };

		[Desc("Non-human infantry actor names excluded from civilian conversion (e.g. dogs, bears, robots).")]
		public readonly HashSet<string> NonHumanInfantry = new() { "dog", "japadog", "polarbear", "robotarcher" };

		[Desc("Cooldown ticks per actor so multiple leaflet bursts in one flyover roll each unit only once.")]
		public readonly int PerPassRollCooldown = 180;

		public override void DoImpact(in Target target, WarheadArgs args)
		{
			var firedBy = args.SourceActor;
			if (firedBy == null)
				return;

			var world = firedBy.World;
			var pos = target.Type != TargetType.Invalid ? target.CenterPosition : firedBy.CenterPosition;
			var now = world.WorldTick;
			var rng = world.SharedRandom;
			var newOwner = firedBy.Owner;

			var neutral = world.Players.FirstOrDefault(p => p.InternalName == "Neutral")
				?? world.Players.FirstOrDefault(p => p.NonCombatant);

			var actors = world.FindActorsOnCircle(pos, Range).OrderBy(a => a.ActorID).ToList();

			// 0. Per-sortie 50% chance for ONE enemy combat unit (infantry OR armor) to defect as a commandable Japanese loyalist!
			Actor defectedLoyalist = null;
			if (LoyalistDefectChance > 0 && newOwner != null && !newOwner.NonCombatant)
			{
				var loyalistCandidates = actors.Where(a =>
				{
					if (a == firedBy || a.IsDead || !a.IsInWorld || a.Disposed)
						return false;
					if (a.Owner.NonCombatant || !ValidRelationships.HasRelationship(newOwner.RelationshipWith(a.Owner)))
						return false;
					if (LoyalistExcludedActors.Contains(a.Info.Name.ToLowerInvariant()))
						return false;
					if (a.TraitOrDefault<Mobile>() == null)
						return false;
					var t = a.GetEnabledTargetTypes();
					return t.Contains("Infantry") || t.Contains("Vehicle");
				}).ToList();

				if (loyalistCandidates.Count > 0)
				{
					var sortieMap = LastLoyalistSortieTicks.GetOrCreateValue(world);
					if (!sortieMap.TryGetValue(newOwner, out var lastTick) || now - lastTick >= LoyalistSortieCooldown)
					{
						sortieMap[newOwner] = now;
						if (rng.Next(100) < LoyalistDefectChance)
						{
							defectedLoyalist = loyalistCandidates[rng.Next(loyalistCandidates.Count)];
							var loyalist = defectedLoyalist;
							var lpos = loyalist.CenterPosition;

							Game.Sound.Play(SoundType.World, "archer_revenge.wav", lpos);

							world.AddFrameEndTask(w =>
							{
								if (loyalist.IsDead || loyalist.Disposed || !loyalist.IsInWorld)
									return;

								loyalist.ChangeOwner(newOwner);
								loyalist.CancelActivity();

								// Switch AutoTarget stance to AttackAnything so the loyalist immediately engages nearby former allies!
								var at = loyalist.TraitOrDefault<AutoTarget>();
								if (at != null)
									at.SetStance(loyalist, UnitStance.AttackAnything);

								// Actively acquire and attack the nearest nearby enemy immediately
								var nearestEnemy = w.FindActorsOnCircle(loyalist.CenterPosition, WDist.FromCells(14))
									.Where(e => e != loyalist && !e.IsDead && e.IsInWorld && !e.Disposed
										&& !e.Owner.NonCombatant && newOwner.RelationshipWith(e.Owner) == PlayerRelationship.Enemy
										&& (e.GetEnabledTargetTypes().Contains("Infantry") || e.GetEnabledTargetTypes().Contains("Vehicle") || e.GetEnabledTargetTypes().Contains("Structure")))
									.OrderBy(e => (e.CenterPosition - loyalist.CenterPosition).HorizontalLengthSquared)
									.ThenBy(e => e.ActorID)
									.FirstOrDefault();

								if (nearestEnemy != null)
								{
									var atkOrder = new Order("Attack", loyalist, Target.FromActor(nearestEnemy), false);
									foreach (var r in loyalist.TraitsImplementing<IResolveOrder>())
										r.ResolveOrder(loyalist, atkOrder);
								}

								w.Add(new SpriteEffect(loyalist.CenterPosition, w, "explosion", "leaflet_cloud", "effect"));
							});
						}
					}
				}
			}

			foreach (var victim in actors)
			{
				if (victim == firedBy || victim == defectedLoyalist || victim.IsDead || !victim.IsInWorld || victim.Disposed)
					continue;

				if (victim.Owner.NonCombatant || !ValidRelationships.HasRelationship(firedBy.Owner.RelationshipWith(victim.Owner)))
					continue;

				// Roll each actor at most once per propaganda plane pass
				var stamp = LastRollTicks.GetOrCreateValue(victim);
				if (stamp.Tick > 0 && now - stamp.Tick < PerPassRollCooldown)
					continue;
				stamp.Tick = now;

				var name = victim.Info.Name.ToLowerInvariant();
				var targets = victim.GetEnabledTargetTypes();

				// 1. Human infantry -> 30% chance to permanently become a peaceful neutral civilian
				if (targets.Contains("Infantry") && !NonHumanInfantry.Contains(name))
				{
					var armor = victim.TraitOrDefault<Armor>();
					var isHumanArmor = armor == null || armor.Info.Type == "None";
					if (isHumanArmor && neutral != null && rng.Next(100) < HumanConvertChance)
					{
						var loc = victim.Location;
						var cpos = victim.CenterPosition;
						var facing = victim.TraitOrDefault<IFacing>()?.Facing ?? WAngle.Zero;
						var civType = CivilianActors[rng.Next(CivilianActors.Length)];

						world.AddFrameEndTask(w =>
						{
							if (victim.IsDead || victim.Disposed)
								return;

							w.CreateActor(civType, new TypeDictionary
							{
								new OwnerInit(neutral),
								new LocationInit(loc),
								new CenterPositionInit(cpos),
								new FacingInit(facing)
							});

							// Peaceful transition: remove combatant cleanly without death gore
							if (victim.IsInWorld)
								w.Remove(victim);
							victim.Dispose();
						});
					}

					continue;
				}

				// 2. Armored / mechanized ground vehicles -> 50% chance for 60s uncontrollable Moral Distress
				var distress = victim.TraitOrDefault<MoralDistress>();
				if (distress != null && rng.Next(100) < VehicleDistressChance)
				{
					var ext = victim.TraitsImplementing<ExternalCondition>()
						.FirstOrDefault(t => t.Info.Condition == DistressCondition && t.CanGrantCondition(firedBy));
					if (ext != null)
						ext.GrantCondition(victim, firedBy, DistressDuration);
				}
			}
		}
	}

	// =========================================================================
	// 8. QuakeFissureWarhead & QuakeCrackEffect: Renders lasting ground cracks
	//    underneath units after Japan's subterranean Earthquake Nuke!
	// =========================================================================
	[Desc("Spawns persistent jagged seismic ground crack effects across the earthquake blast area.")]
	public class QuakeFissureWarhead : Warhead
	{
		[Desc("Sprite image for the ground crack.")]
		public readonly string Image = "quakecrack";

		[Desc("Sprite sequence name for the ground crack.")]
		public readonly string Sequence = "idle";

		[Desc("Palette for the ground crack.")]
		public readonly string Palette = "effect";

		[Desc("Number of crack clusters spawned around ground zero.")]
		public readonly int Count = 6;

		[Desc("Spread radius of ground cracks around epicenter.")]
		public readonly WDist Spread = new(3584);

		[Desc("Ticks the ground cracks remain visible on the terrain (1125 = 45 seconds).")]
		public readonly int Duration = 1125;

		public override void DoImpact(in Target target, WarheadArgs args)
		{
			var firedBy = args.SourceActor;
			if (firedBy == null)
				return;

			var world = firedBy.World;
			var center = target.Type != TargetType.Invalid ? target.CenterPosition : firedBy.CenterPosition;
			// Purely visual fissures: use CosmeticRandom so synced SharedRandom is untouched!
			var rng = Game.CosmeticRandom;

			world.AddFrameEndTask(w =>
			{
				// Central giant crack right at epicenter
				w.Add(new QuakeCrackEffect(w, center, Image, Sequence, Palette, Duration));

				// Radiating tectonic fissures around epicenter
				for (var i = 0; i < Count; i++)
				{
					var ang = (i * (2.0 * Math.PI / Count)) + (rng.Next(-30, 31) * 0.01);
					var r = rng.Next(Spread.Length / 3, Spread.Length);
					var off = new WVec((int)(Math.Cos(ang) * r), (int)(Math.Sin(ang) * r), 0);
					var p = center + off;
					var cell = w.Map.CellContaining(p);
					if (w.Map.Contains(cell))
						w.Add(new QuakeCrackEffect(w, p, Image, Sequence, Palette, Duration - rng.Next(0, 150)));
				}
			});
		}
	}

	public class QuakeCrackEffect : IEffect
	{
		readonly WPos pos;
		readonly Animation anim;
		readonly string palette;
		readonly int duration;
		int ticks;

		public QuakeCrackEffect(World world, WPos pos, string image, string sequence, string palette, int duration)
		{
			this.pos = new WPos(pos.X, pos.Y, 0);
			this.palette = palette;
			this.duration = Math.Max(25, duration);
			anim = new Animation(world, image);
			anim.Play(sequence);
		}

		public void Tick(World world)
		{
			anim.Tick();
			if (++ticks >= duration)
				world.AddFrameEndTask(w => w.Remove(this));
		}

		public IEnumerable<IRenderable> Render(WorldRenderer wr)
		{
			if (wr.World.FogObscures(pos))
				return SpriteRenderable.None;

			return anim.Render(pos, wr.Palette(palette));
		}
	}

	// =========================================================================
	// 11. NapalmBurnZoneWarhead: 60-second persistent wide-radius Napalm Nuke
	//     burning inferno field (+150% radius, deals 2nd half of nuke damage over 60s)
	// =========================================================================
	[Desc("Spawns a persistent 60-second burning napalm zone that continuously damages everything inside its radius.")]
	public class NapalmBurnZoneWarhead : Warhead
	{
		[Desc("Radius of the persistent burning napalm inferno.")]
		public readonly WDist Radius = WDist.FromCells(12) + new WDist(512);

		[Desc("Total burn duration in ticks (1500 ticks = 60 seconds at 25 ticks/sec).")]
		public readonly int Duration = 1500;

		[Desc("Ticks between burn damage pulses.")]
		public readonly int TickInterval = 15;

		[Desc("Base burn damage per pulse at ground zero (100 pulses x 200 = 20000 total core DoT).")]
		public readonly int DamagePerTick = 200;

		[Desc("Number of persistent flame animations scattered across the napalm zone.")]
		public readonly int FlameCount = 36;

		[Desc("Damage types for burning napalm ticks.")]
		public readonly BitSet<DamageType> DamageTypes = default;

		public override void DoImpact(in Target target, WarheadArgs args)
		{
			var firedBy = args.SourceActor;
			if (firedBy == null)
				return;

			var world = firedBy.World;
			var center = target.Type != TargetType.Invalid ? target.CenterPosition : firedBy.CenterPosition;
			world.AddFrameEndTask(w => w.Add(new NapalmBurnFieldEffect(w, firedBy, center, Radius, Duration, TickInterval, DamagePerTick, FlameCount, DamageTypes)));
		}
	}

	public class NapalmBurnFieldEffect : IEffect, ISync
	{
		readonly Actor sourceActor;
		readonly WPos center;
		readonly WDist radius;
		readonly int duration;
		readonly int tickInterval;
		readonly int damagePerTick;
		readonly BitSet<DamageType> damageTypes;
		readonly List<(WPos Pos, Animation Anim, int StartTick, int EndTick)> flames = new();
		[Sync]
		int ticks;

		public NapalmBurnFieldEffect(World world, Actor sourceActor, WPos center, WDist radius, int duration, int tickInterval, int damagePerTick, int flameCount, BitSet<DamageType> damageTypes)
		{
			this.sourceActor = sourceActor;
			this.center = new WPos(center.X, center.Y, 0);
			this.radius = radius;
			this.duration = Math.Max(25, duration);
			this.tickInterval = Math.Max(1, tickInterval);
			this.damagePerTick = damagePerTick;
			this.damageTypes = damageTypes;

			// Purely visual fire positions use CosmeticRandom (never desyncs SharedRandom!)
			var rng = Game.CosmeticRandom;
			var images = new[] { "burn-l", "burn-m", "burn-s" };
			for (var i = 0; i < flameCount; i++)
			{
				var ang = rng.Next(0, 6283) * 0.001;
				var frac = Math.Sqrt(rng.Next(0, 1000) / 1000.0);
				var r = (int)(frac * radius.Length * 0.92);
				var p = new WPos(this.center.X + (int)(Math.Cos(ang) * r), this.center.Y + (int)(Math.Sin(ang) * r), 0);
				if (!world.Map.Contains(world.Map.CellContaining(p)))
					continue;

				var img = frac < 0.40 ? images[0] : (frac < 0.72 ? images[1] : images[2]);
				var anim = new Animation(world, img);
				anim.PlayRepeating("loop");
				var startOff = rng.Next(0, 20);
				var endTick = this.duration - rng.Next(0, 120);
				flames.Add((p, anim, startOff, endTick));
			}
		}

		public void Tick(World world)
		{
			ticks++;
			if (ticks >= duration)
			{
				world.AddFrameEndTask(w => w.Remove(this));
				return;
			}

			foreach (var f in flames)
				if (ticks >= f.StartTick && ticks < f.EndTick)
					f.Anim.Tick();

			// Purely visual flame bursts & smoke use CosmeticRandom!
			var rng = Game.CosmeticRandom;
			if (ticks % 6 == 0 && ticks < duration - 30)
			{
				var ang = rng.Next(0, 6283) * 0.001;
				var frac = Math.Sqrt(rng.Next(0, 1000) / 1000.0);
				var r = (int)(frac * radius.Length * 0.88);
				var p = new WPos(center.X + (int)(Math.Cos(ang) * r), center.Y + (int)(Math.Sin(ang) * r), 128);
				if (world.Map.Contains(world.Map.CellContaining(p)))
				{
					var seq = rng.Next(0, 3) == 0 ? "napalm" : "building_napalm";
					if (rng.Next(0, 3) == 0)
						world.AddFrameEndTask(w => w.Add(new SpriteEffect(p, w, "explosion", seq, "effect")));
					else
						world.AddFrameEndTask(w => w.Add(new SpriteEffect(p, w, "smokey", "idle", "effect")));
				}
			}

			if (ticks % 75 == 10)
				Game.Sound.Play(SoundType.World, "firebl3.aud", center);

			// Pure deterministic 64-bit integer burn damage across all CPU architectures!
			if (ticks % tickInterval == 0)
			{
				var actors = world.FindActorsInCircle(center, radius);
				var attacker = sourceActor ?? world.WorldActor;
				var maxR = Math.Max(1, radius.Length);
				foreach (var a in actors)
				{
					if (a.IsDead || !a.IsInWorld || a.TraitOrDefault<IHealth>() == null)
						continue;

					if (world.Map.DistanceAboveTerrain(a.CenterPosition).Length > 512)
						continue;

					var dist = Math.Min((long)(a.CenterPosition - center).HorizontalLength, maxR);
					// Smooth integer falloff: 1000 at core -> 300 at outer edge
					var falloff = 1000L - (700L * dist) / maxR;

					var armorPct = 100L;
					var armor = a.TraitOrDefault<Armor>();
					if (armor != null)
					{
						var t = armor.Info.Type;
						if (t == "Wood")
							armorPct = 60L;
						else if (t == "Concrete")
							armorPct = 35L;
					}

					var dmg = Math.Max(15, (int)((damagePerTick * falloff * armorPct) / 100000L));
					a.InflictDamage(attacker, new Damage(dmg, damageTypes));
				}
			}
		}

		public IEnumerable<IRenderable> Render(WorldRenderer wr)
		{
			var palette = wr.Palette("effect");
			foreach (var f in flames)
			{
				if (ticks < f.StartTick || ticks >= f.EndTick)
					continue;
				if (wr.World.FogObscures(f.Pos))
					continue;

				foreach (var r in f.Anim.Render(f.Pos, palette))
					yield return r;
			}
		}
	}

	// =========================================================================
	// 12. ChemBlindWarhead: Japan Chemical Tank blinding aerosol — disorients
	//     enemy infantry & vehicles for 5 seconds (with anti-permastun immunity!)
	// =========================================================================
	[Desc("Blinds and disorients enemy infantry and vehicles for 5 seconds so they cannot move or take action (respects anti-permastun cooldown).")]
	public class ChemBlindWarhead : Warhead
	{
		[Desc("Splash radius of the blinding chemical cloud.")]
		public readonly WDist Range = new(1792);

		[Desc("Duration of chemical blindness/disorientation in ticks (125 = 5 seconds).")]
		public readonly int Duration = 125;

		[Desc("ExternalCondition name granted for disorientation.")]
		public readonly string Condition = "disoriented";

		public override void DoImpact(in Target target, WarheadArgs args)
		{
			var firedBy = args.SourceActor;
			if (firedBy == null)
				return;

			var world = firedBy.World;
			var pos = target.Type != TargetType.Invalid ? target.CenterPosition : firedBy.CenterPosition;

			// Sort by ActorID for 100% multiplayer determinism across all CPUs!
			var victims = world.FindActorsOnCircle(pos, Range)
				.Where(a => a != firedBy && !a.IsDead && a.IsInWorld && !a.Disposed)
				.OrderBy(a => a.ActorID)
				.ToList();

			foreach (var victim in victims)
			{
				if (!IsValidAgainst(victim, firedBy))
					continue;

				var dis = victim.TraitOrDefault<Disoriented>();
				if (dis == null || dis.IsChemImmune(world))
					continue;

				var ext = victim.TraitsImplementing<ExternalCondition>()
					.FirstOrDefault(t => t.Info.Condition == Condition && t.CanGrantCondition(firedBy));
				if (ext != null)
					ext.GrantCondition(victim, firedBy, Duration);
			}
		}
	}

	// =========================================================================
	// 4e. SonicUnburrowWarhead: Didgeridoo Sonic Tower shockwave forces
	//     underground Subterranean Drillers to emergency-surface!
	// =========================================================================
	[Desc("Forces any underground Subterranean Drillers in range to emergency-surface.")]
	public class SonicUnburrowWarhead : Warhead
	{
		[Desc("Radius to shake underground drillers to the surface.")]
		public readonly WDist Range = WDist.FromCells(4);

		public override void DoImpact(in Target target, WarheadArgs args)
		{
			var firedBy = args.SourceActor;
			if (firedBy == null)
				return;

			var world = firedBy.World;
			var pos = target.Type != TargetType.Invalid ? target.CenterPosition : firedBy.CenterPosition;
			var maxSq = (long)Range.Length * Range.Length;

			var drillers = world.ActorsHavingTrait<SubterraneanDriller>()
				.Where(a => !a.IsDead && !a.Disposed && a.OccupiesSpace != null
					&& firedBy.Owner.RelationshipWith(a.Owner) == PlayerRelationship.Enemy
					&& (a.CenterPosition - pos).HorizontalLengthSquared <= maxSq)
				.OrderBy(a => a.ActorID)
				.ToList();

			foreach (var d in drillers)
				d.TraitOrDefault<SubterraneanDriller>()?.ForceEmergencySurface();
		}
	}
}

namespace OpenRA.Mods.Ratc.Widgets.Logic
{
	public class StorySlideshowLogic : ChromeLogic
	{
		sealed class StorySlide
		{
			public string Collection;
			public string Image;
			public string Chapter;
			public string Headline;
			public string Body;
		}

		static bool hasShownOnLaunch;

		static readonly StorySlide[] Slides =
		{
			new()
			{
				Collection = "storyslides-a",
				Image = "slide1",
				Chapter = "ACT I OF VIII // BETRAYAL IN CANADA - ESCAPE TO JAPAN",
				Headline = "PACIFIC NUCLEAR SUBMARINE ESCAPE",
				Body = "FRAMED BY OTTAWA FOR HIS RADICAL WEAPONS RESEARCH, DR. ARCHER HIJACKED A STEALTH NUCLEAR SUB AND FLED TO TOKYO—THREATENING THE PEACE OF THE CORAL SEA AND WESTERN PACIFIC, IGNITING TOTAL WAR BETWEEN THE ALLIES (CANADA, AUSTRALIA & UK) AND AXIS (JAPAN, ITALY & GERMANY)."
			},
			new()
			{
				Collection = "storyslides-a",
				Image = "slide2",
				Chapter = "ACT II OF VIII // AXIS DOSSIER",
				Headline = "DR. ARCHER EVANS (JAPAN)",
				Body = "ONCE CANADA'S GREATEST SCIENTIST, DR. ARCHER NOW RULES JAPAN'S SECRET RESEARCH CITADEL AND ADVANCED CYBERNETICS LAB. CLOAKED IN AN OPTICAL STEALTH LAB COAT—AND PILOTING HIS TOWERING MEGA-MECH—HE FORGED AN AXIS PACT WITH IMPERIAL ITALY AND GERMANY FOR VENGEANCE."
			},
			new()
			{
				Collection = "storyslides-a",
				Image = "slide3",
				Chapter = "ACT III OF VIII // JAPAN'S WAR DOCTRINE",
				Headline = "INSTRUMENTS OF VENGEANCE",
				Body = "JAPAN STRIKES WITH RUTHLESS HIGH-TECH AGGRESSION: AN ADVANCED CYBERNETICS LAB BUILDING SHOGUN MECHS AND DR. ARCHER'S TRI-WEAPON MEGA-MECH, PLUS THERMAL, CHEMICAL-BLINDING, AND NUCLEAR ARMOR, PROPAGANDA SORTIES, AND TECTONIC SUPERWEAPONS."
			},
			new()
			{
				Collection = "storyslides-a",
				Image = "slide4",
				Chapter = "ACT IV OF VIII // ALLIED DOSSIER",
				Headline = "GENERAL OWEN EVANS (CANADA)",
				Body = "FURIOUS AT HIS BROTHER'S ESCAPE, CANADA DISPATCHED THE ONE COMMANDER WHO KNOWS HOW ARCHER THINKS—GENERAL OWEN EVANS. SUPER-MUSCULAR AND FEARLESS, HE RALLIED BOTH THE UK AND HIS AUSTRALIAN COUSINS TO BRING ARCHER HOME."
			},
			new()
			{
				Collection = "storyslides-b",
				Image = "slide5",
				Chapter = "ACT V OF VIII // CANADA'S WAR DOCTRINE",
				Headline = "THE NORTHERN TASK FORCE",
				Body = "CANADA DOMINATES THROUGH ARCTIC CRYO-WARFARE AND COMBINED-ARMS PRECISION: FREEZING ENEMY ARMOR AND BUILDINGS SOLID (+25% DAMAGE), TUNNELING WITH SUBTERRANEAN DRILLERS, HACKING ENEMY NUKES WITH DR. DAVID EVANS, AND STRIKING WITH ICE ICBMS."
			},
			new()
			{
				Collection = "storyslides-b",
				Image = "slide7",
				Chapter = "ACT VI OF VIII // CORAL SEA ALLIANCE - AUSTRALIA",
				Headline = "THE OUTBACK COUSINS JOIN THE FIGHT",
				Body = "ANSWERING COUSIN OWEN'S CALL ACROSS THE CORAL SEA, AUSTRALIA ENTERS THE WAR! LEXIE (SUPER KANGAROO), AIDAN (STEALTH BOMBER), ZAC (BUSHRANGER TANK), AND TYLER (V8 INTERCEPTOR) LEAD ARMORED WILDLIFE, SONIC TOWERS, AND RED CYCLONES TO STOP DR. ARCHER."
			},
			new()
			{
				Collection = "storyslides-c",
				Image = "slide8",
				Chapter = "ACT VII OF VIII // IMPERIAL ITALY ENTERS THE WAR",
				Headline = "EMPEROR ANNABELLA & THE IMPERIAL LEGIONS",
				Body = "ACCEPTING JAPAN'S INVITATION TO CRUSH THE ALLIES IN A WAR, ITALY ATTACKS WITH DESERT AND ALPINE INFANTRY WITH UNSTOPPABLE FORCE. WITH ITALY IN THE WAR, THE ALLIES' CHANCES OF WINNING ARE SLIM....."
			},
			new()
			{
				Collection = "storyslides-b",
				Image = "slide6",
				Chapter = "ACT VIII OF VIII // FINAL DIRECTIVE",
				Headline = "RED ALERT: THE REVENGE OF DR. ARCHER",
				Body = "GENERAL OWEN AND HIS AUSTRALIAN COUSINS ON ONE SIDE. DR. ARCHER, EMPEROR ANNABELLA, AND THEIR IRON LEGIONS ON THE OTHER. CANADA, AUSTRALIA & UK AGAINST JAPAN, ITALY & GERMANY. COMMANDER... THE BATTLE BEGINS NOW."
			}
		};

		bool isVisible;
		int currentSlide;
		int subAnimTick;
		int typedChars;
		int typePauseTicks;
		int visibleTypedCount;
		int cursorTick;
		ISound storyMusic;

		[ObjectCreator.UseCtor]
		public StorySlideshowLogic(Widget widget)
		{
			if (!hasShownOnLaunch)
			{
				hasShownOnLaunch = true;
				isVisible = true;
				ResetTypewriter();
				StartStoryMusic();
			}

			widget.IsVisible = () => isVisible;

			var menus = widget.Parent?.GetOrNull("MENUS");
			if (menus != null)
				menus.IsVisible = () => !isVisible;

			var replayButton = widget.Parent?.GetOrNull<ButtonWidget>("REPLAY_STORY_BUTTON");
			if (replayButton != null)
			{
				replayButton.IsVisible = () => !isVisible;
				replayButton.OnClick = () =>
				{
					currentSlide = 0;
					subAnimTick = 0;
					ResetTypewriter();
					isVisible = true;
					StartStoryMusic();
				};
			}

			var slideImage = widget.Get<ImageWidget>("STORY_IMAGE");
			slideImage.GetImageCollection = () => Slides[currentSlide].Collection;
			slideImage.GetImageName = () => Slides[currentSlide].Image;

			// Live animated submarine gliding across the Pacific from Canada (left) to Japan (right) on Slide 1!
			var subWidget = widget.GetOrNull<ImageWidget>("STORY_SUB");
			if (subWidget != null)
				subWidget.IsVisible = () => isVisible && currentSlide == 0;

			var clickArea = widget.GetOrNull<ColorBlockWidget>("STORY_CLICK_AREA");
			if (clickArea != null)
				clickArea.OnMouseUp = _ => HandleSlideClick();

			var textBg = widget.GetOrNull<ColorBlockWidget>("STORY_TEXT_BG");
			if (textBg != null)
				textBg.OnMouseUp = _ => HandleSlideClick();

			widget.Get<LabelWidget>("STORY_CHAPTER").GetText = () => Slides[currentSlide].Chapter;
			widget.Get<LabelWidget>("STORY_HEADLINE").GetText = () => Slides[currentSlide].Headline;
			widget.Get<LabelWidget>("STORY_BODY").GetText = GetTypedBodyText;
			widget.Get<LabelWidget>("STORY_COUNTER").GetText = () => $"{currentSlide + 1} / {Slides.Length}";

			var progress = widget.GetOrNull<ProgressBarWidget>("STORY_PROGRESS");
			if (progress != null)
				progress.GetPercentage = () => Math.Clamp((currentSlide + 1) * 100 / Slides.Length, 0, 100);

			var prevBtn = widget.Get<ButtonWidget>("STORY_PREV_BUTTON");
			prevBtn.IsDisabled = () => currentSlide <= 0;
			prevBtn.OnClick = PrevSlide;

			var nextBtn = widget.Get<ButtonWidget>("STORY_NEXT_BUTTON");
			nextBtn.GetText = () => currentSlide >= Slides.Length - 1 ? "Enter Game >" : "Next >";
			nextBtn.OnClick = NextSlide;

			var skipBtn = widget.Get<ButtonWidget>("STORY_SKIP_BUTTON");
			skipBtn.OnClick = Dismiss;

			var ticker = widget.Get<LogicTickerWidget>("STORY_TICKER");
			ticker.OnTick = () =>
			{
				if (!isVisible)
					return;

				if (Game.Sound.MusicPlaying)
					Game.Sound.PauseMusic();

				// 80s arcade tick-tick-tick typewriter reveal + blinking block cursor!
				cursorTick++;
				var full = Slides[currentSlide].Body;
				if (typedChars < full.Length)
				{
					if (typePauseTicks > 0)
						typePauseTicks--;
					else
					{
						typedChars++;
						var ch = full[typedChars - 1];
						if (!char.IsWhiteSpace(ch))
						{
							visibleTypedCount++;
							if (visibleTypedCount % 2 == 1)
								Game.Sound.Play(SoundType.UI, "retro_tick.wav");
						}

						if (ch == '.' || ch == '!' || ch == '?')
							typePauseTicks = 5;
						else if (ch == ',' || ch == ':' || ch == '\u2014')
							typePauseTicks = 2;
					}
				}

				if (subWidget != null && currentSlide == 0)
				{
					// Smooth 5.5-second loop westbound across the North Pacific arc: Vancouver, Canada (right: 698,233) -> Tokyo, Japan (left: 169,317)
					subAnimTick = (subAnimTick + 1) % 140;
					var t = subAnimTick / 139.0;
					var subX = (int)Math.Round(20 + (698.0 + (169.0 - 698.0) * t) - 55.0);
					var subY = (int)Math.Round(72 + (233.0 + (317.0 - 233.0) * t + 45.0 * Math.Sin(Math.PI * t)) - 25.0 + 2.5 * Math.Sin(subAnimTick * 0.28));
					subWidget.Bounds = new Rectangle(subX, subY, 110, 50);
				}
			};
		}

		string GetTypedBodyText()
		{
			var full = Slides[currentSlide].Body;
			var len = Math.Clamp(typedChars, 0, full.Length);
			var showCursor = len < full.Length || ((cursorTick / 8) % 2 == 0);
			return showCursor ? full.Substring(0, len) + "\u2588" : full.Substring(0, len);
		}

		void ResetTypewriter()
		{
			typedChars = 0;
			typePauseTicks = 2;
			visibleTypedCount = 0;
			cursorTick = 0;
		}

		void HandleSlideClick()
		{
			var fullLen = Slides[currentSlide].Body.Length;
			if (typedChars < fullLen)
			{
				typedChars = fullLen;
				typePauseTicks = 0;
				return;
			}

			NextSlide();
		}

		void PrevSlide()
		{
			if (currentSlide > 0)
			{
				currentSlide--;
				ResetTypewriter();
			}
		}

		void NextSlide()
		{
			if (currentSlide < Slides.Length - 1)
			{
				currentSlide++;
				ResetTypewriter();
			}
			else
				Dismiss();
		}

		void StartStoryMusic()
		{
			StopStoryMusic(false);
			Game.Sound.PauseMusic();
			storyMusic = Game.Sound.PlayLooped(SoundType.UI, "story_theme.wav");
		}

		void StopStoryMusic(bool resumeMenuMusic)
		{
			if (storyMusic != null)
			{
				Game.Sound.StopSound(storyMusic);
				storyMusic = null;
			}

			if (resumeMenuMusic)
				Game.Sound.PlayMusic();
		}

		void Dismiss()
		{
			isVisible = false;
			StopStoryMusic(true);
			Game.RunAfterTick(Ui.ResetTooltips);
		}

		protected override void Dispose(bool disposing)
		{
			StopStoryMusic(false);
			base.Dispose(disposing);
		}
	}
}
