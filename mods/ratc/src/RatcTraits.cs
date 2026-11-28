using System;
using System.Collections.Generic;
using System.Linq;
using OpenRA;
using OpenRA.Activities;
using OpenRA.Effects;
using OpenRA.GameRules;
using OpenRA.Graphics;
using OpenRA.Mods.Common;
using OpenRA.Mods.Common.Activities;
using OpenRA.Mods.Common.Effects;
using OpenRA.Mods.Common.Graphics;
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
	// 3. CryoFrozen: Completely freezes movement AND weapon fire while active
	// =========================================================================
	[Desc("Completely immobilizes and prevents weapon firing while enabled (used by Canadian Cryo weapons).")]
	public class CryoFrozenInfo : ConditionalTraitInfo
	{
		public override object Create(ActorInitializer init) { return new CryoFrozen(this); }
	}

	public class CryoFrozen : ConditionalTrait<CryoFrozenInfo>, ISpeedModifier, IRangeModifier, IReloadModifier, ITick
	{
		bool wasFrozen;

		public CryoFrozen(CryoFrozenInfo info)
			: base(info) { }

		int ISpeedModifier.GetSpeedModifier() { return IsTraitDisabled ? 100 : 0; }

		int IRangeModifier.GetRangeModifier() { return IsTraitDisabled ? 100 : 0; }

		int IReloadModifier.GetReloadModifier() { return IsTraitDisabled ? 100 : 10000; }

		void ITick.Tick(Actor self)
		{
			var frozen = !IsTraitDisabled;
			if (frozen)
			{
				if (!wasFrozen || self.CurrentActivity != null)
					self.CancelActivity();
			}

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
			var pct = (int)Math.Round(100.0 * Math.Pow(0.5, hitCount));
			return Math.Max(info.MinSpeedPercent, pct);
		}
	}
}

namespace OpenRA.Mods.Ratc.Warheads
{
	using OpenRA.Mods.Ratc.Traits;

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
				Chapter = "ACT I OF VII  //  BETRAYAL IN CANADA",
				Headline = "FRAMED BY OTTAWA",
				Body = "Dr. Archer Evans was a brilliant scientist working on advanced energy and defense research in Canada. When officials deemed his breakthroughs too controversial, the Canadian government moved to silence him—framing him for a crime he never committed."
			},
			new()
			{
				Collection = "storyslides-a",
				Image = "slide2",
				Chapter = "ACT II OF VII  //  PACIFIC EXILE",
				Headline = "ESCAPE BY NUCLEAR SUBMARINE",
				Body = "Refusing to rot in a secret Canadian prison, Dr. Archer hijacked a prototype nuclear submarine and vanished beneath the icy Pacific. Surfacing in Tokyo, he offered his unmatched genius to Japan—vowing to help them prepare for total war."
			},
			new()
			{
				Collection = "storyslides-a",
				Image = "slide3",
				Chapter = "ACT III OF VII  //  BROTHER AGAINST BROTHER",
				Headline = "GENERAL OWEN TAKES COMMAND",
				Body = "Furious at the escape, Canada sent the one man relentless enough to hunt Dr. Archer down—his own brother, General Owen. Incredibly muscular, fiercely disciplined, and leading Canada's British-heritage forces, Ice Tanks, Ice Turrets, and Jetpack Enhanced Soldiers, Owen marches to bring Archer back."
			},
			new()
			{
				Collection = "storyslides-a",
				Image = "slide4",
				Chapter = "ACT IV OF VII  //  GROUND DIVISION",
				Headline = "INSTRUMENTS OF VENGEANCE",
				Body = "First came the Japanese Flame Tank—reborn from a banned Canadian geothermal plasma experiment Ottawa tried to bury. Beside it roll Atomic Archer Tanks firing colourful delayed-detonation shells and AA missiles, backed by cybernetic Robot Soldiers."
			},
			new()
			{
				Collection = "storyslides-b",
				Image = "slide5",
				Chapter = "ACT V OF VII  //  IMPERIAL AIR CORPS",
				Headline = "SKIES OF FIRE",
				Body = "Above the Pacific theater, Japan deploys an elite new air wing. Agile Zero Fighters and rotary-cannon Gatling Planes dominate the skies, while fast Kamikaze Planes deliver sudden, fiery tactical strikes behind enemy lines."
			},
			new()
			{
				Collection = "storyslides-b",
				Image = "slide6",
				Chapter = "ACT VI OF VII  //  ARCHER R&D PROTOTYPES",
				Headline = "THE FUTURE OF WAR",
				Body = "Dr. Archer's newest prototypes now enter combat: futuristic Chrono Ore Trucks that warp straight back to the refinery, modern Drone Trucks launching triple attack swarms, and Healing Battle Flags that mend friendly units in the field."
			},
			new()
			{
				Collection = "storyslides-b",
				Image = "slide7",
				Chapter = "ACT VII OF VII  //  FINAL DIRECTIVE",
				Headline = "RED ALERT: THE REVENGE OF DR. ARCHER",
				Body = "Two brothers. Two high-tech nations on a collision course. General Owen's Canadian forces brace in the north while Dr. Archer's Japanese war machine prepares to strike. Commander—Red Alert: The Revenge of Dr. Archer begins now."
			}
		};

		bool isVisible;
		int currentSlide;
		ISound storyMusic;

		[ObjectCreator.UseCtor]
		public StorySlideshowLogic(Widget widget)
		{
			if (!hasShownOnLaunch)
			{
				hasShownOnLaunch = true;
				isVisible = true;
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
					isVisible = true;
					StartStoryMusic();
				};
			}

			var slideImage = widget.Get<ImageWidget>("STORY_IMAGE");
			slideImage.GetImageCollection = () => Slides[currentSlide].Collection;
			slideImage.GetImageName = () => Slides[currentSlide].Image;

			var clickArea = widget.GetOrNull<ColorBlockWidget>("STORY_CLICK_AREA");
			if (clickArea != null)
				clickArea.OnMouseUp = _ => NextSlide();

			var textBg = widget.GetOrNull<ColorBlockWidget>("STORY_TEXT_BG");
			if (textBg != null)
				textBg.OnMouseUp = _ => NextSlide();

			widget.Get<LabelWidget>("STORY_CHAPTER").GetText = () => Slides[currentSlide].Chapter;
			widget.Get<LabelWidget>("STORY_HEADLINE").GetText = () => Slides[currentSlide].Headline;
			widget.Get<LabelWidget>("STORY_BODY").GetText = () => Slides[currentSlide].Body;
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
			};
		}

		void PrevSlide()
		{
			if (currentSlide > 0)
				currentSlide--;
		}

		void NextSlide()
		{
			if (currentSlide < Slides.Length - 1)
				currentSlide++;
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
