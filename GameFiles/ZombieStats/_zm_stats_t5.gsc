#include maps\_utility;
#include common_scripts\utility;
#include maps\_zombiemode_utility;

// ─────────────────────────────────────────────────────────────────
// T5 Zombie Stats — Game Log Event Emitter
// ─────────────────────────────────────────────────────────────────
//
// This script is the T5 (Black Ops 1) port of _zm_stats_t4.gsc.
// T5 shares T4's CamelCase callback naming and stable callback
// chain, but has one key difference:
//
//   - Ascension and Shangri La override level.perk_bought_func
//     with ::monkey_perk_bought for monkey round perk tracking,
//     silently discarding any prior hook.
//
// To avoid this, we use the "perk_bought" player notify fired by
// _zombiemode_perks::give_perk() on every perk acquisition,
// rather than hooking level.perk_bought_func directly.
//
// ─────────────────────────────────────────────────────────────────

init()
{
    // Seed the bootstrap dvar so IW4MAdmin can recover the current round
    // when it starts (or reconnects to RCon) mid-match. Updated after every
    // RC event in PrintPlayerRoundData. Defaults to round 1 here so a
    // bootstrap during the very first round still resolves correctly.
    setdvar( "sv_iw4m_zm_round", 1 );

    // Stable per-match ID so IW4MAdmin can stitch a restarted/reconnected
    // process back onto the existing EFZombieMatch row instead of creating
    // a new orphaned match. Two randomints give ~10^12 collision space —
    // overkill for the "at most a few open matches per server" lookup.
    // gettime() returns 0 at init time (engine clock not yet running), so
    // we don't use it here. The lookup index is (ServerId, GameMatchId)
    // so cross-server collisions are harmless either way.
    // Set once per init (= once per map load).
    setdvar( "sv_iw4m_zm_matchid", "" + randomint( 1000000 ) + "_" + randomint( 1000000 ) );

    thread WaitForRoundChange();
    thread WaitForPlayerConnect();
    thread WaitForPowerupSpawned();
    thread WaitForWeaponPurchases();
    thread WaitForDoorPurchases();
    // T5 box detection — Kino-style chests + Der-Riese-derived custom
    // maps. Notify-driven (randomization_done / box_spin_done on
    // chest_origin) with 3-tier user resolution + scoped teddy
    // suppression. See header comment above WaitForMysteryBox.
    thread WaitForMysteryBox();
    thread WaitForBoxTeddySuppression();
    thread WaitForPackAPunch();
    thread WaitForTrapActivations();
    thread WaitForAutoTurrets();
    thread WaitForEasterEggComplete();
    thread WaitForEasterEggSteps();
    thread WatchPowerSwitches();
    thread WatchPowerStateChanges();
    thread WatchZombiesRemaining();

    // --- Zombie Event Log Format --- //
    // Combat events (legacy format): AK, AD, K, D, RD, RC
    // Unified ZE format: down, revive, perk, powerup, weapon, box, door, trap

    SetupCallbacks();
    thread WatchdogCallbacks();
}

// Long-running watchers end on "intermission", not "end_game". Stock also notifies "end_game"
// when the last connected client leaves before a game has started (checkForAllDead), and then
// plays the next game on the same map load, so an "end_game" endon silently killed the
// watchers for that whole match.
SetupCallbacks()
{
    waittillframeend;

    // zombie damage events
    // T5 uses CamelCase callback names (same as T4)
    level.callbackActorDamageOriginal = level.callbackActorDamage;
    level.callbackActorKilledOriginal = level.callbackActorKilled;
    level.callbackActorDamage = ::OnActorDamage;
    level.callbackActorKilled = ::OnActorKilled;

    // player damage events
    level.callbackPlayerDamageOriginal = level.callbackPlayerDamage;
    level.callbackPlayerDamage = ::OnPlayerDamaged;

    // down/revive events
    level.callbackPlayerLastStandOriginal = level.callbackPlayerLastStand;
    level.callbackPlayerLastStand = ::OnPlayerDowned;
}

/////////////////////////////////////////////////////////
// Re-installs our combat-event hooks if a map script
// overwrites them post-init. Stock T5 maps don't do this,
// but custom maps occasionally chain or replace the
// callbacks — without this watchdog we'd silently lose
// AD/AK/D/down events for the rest of the game.
/////////////////////////////////////////////////////////
WatchdogCallbacks()
{
    // Give map scripts time to finish their own init before we start
    // policing — most overrides happen during the first second.
    wait ( 1 );

    for ( ;; )
    {
        if ( level.callbackActorDamage != ::OnActorDamage )
        {
            level.callbackActorDamageOriginal = level.callbackActorDamage;
            level.callbackActorDamage = ::OnActorDamage;
        }

        if ( level.callbackActorKilled != ::OnActorKilled )
        {
            level.callbackActorKilledOriginal = level.callbackActorKilled;
            level.callbackActorKilled = ::OnActorKilled;
        }

        if ( level.callbackPlayerDamage != ::OnPlayerDamaged )
        {
            level.callbackPlayerDamageOriginal = level.callbackPlayerDamage;
            level.callbackPlayerDamage = ::OnPlayerDamaged;
        }

        if ( level.callbackPlayerLastStand != ::OnPlayerDowned )
        {
            level.callbackPlayerLastStandOriginal = level.callbackPlayerLastStand;
            level.callbackPlayerLastStand = ::OnPlayerDowned;
        }

        // Once stable this is essentially free — five-second polling
        // is fine because callback overrides are init-time events.
        wait ( 5 );
    }
}

//-----------------//
//---- Waiters ----//
//-----------------//

/////////////////////////////////////////////////////////
// Waits until a player connects and spawns the
// monitoring threads
/////////////////////////////////////////////////////////
WaitForPlayerConnect()
{
    for ( ;; )
    {
        level waittill( "connecting", player );

        // T5 passes the reviver as a parameter to the player_revived notify
        // so we do not need weapon switch monitoring to identify the reviver
        player thread WaitForPlayerRevive();

        // zm mode does not actually kill a player after down timer expires
        // they get put into spectator without a kill callback
        player thread WaitForPlayerZombified();
        player thread TrackPlayerDowned();
        player thread TrackPlayerSpawned();

        // _zombiemode_perks::give_perk() fires "perk_bought" on the player
        // for every perk acquisition on every map. This is more reliable than
        // level.perk_bought_func which can be overridden by map-specific
        // scripts (e.g. Ascension/Shangri La monkey round tracking)
        player thread WaitForPerkBought();
        // PaP moved to trigger-based polling in init() — see WatchPackAPunch

        ///#
        // todo: remove — debug: give max points for testing
        // Must wait for spawned_player or game overwrites score with default
        //player thread DebugGiveScore();
        //#/
    }
}

/////////////////////////////////////////////////////////
// Waits until a downed player revive timer expires
// Prints a "Kill" event to the game log
/////////////////////////////////////////////////////////
WaitForPlayerZombified()
{
    self endon( "disconnect" );

    for ( ;; )
    {
        // Fired when a player is moved to spectator: after a bleed-out, but also for a mid-game
        // joiner waiting for the next round. Only a player who went down can have died.
        self waittill( "zombified" );

        if ( !IsDefined( self.iw4m_downed ) || !self.iw4m_downed )
        {
            self.iw4m_in_match = false;
            continue;
        }

        self.iw4m_downed = false;

        logPrint( "GSE;K;" + BuildPlayerInfoString( self ) + ";-1;-1;axis;Zombie;default_weapon;0;MOD_MELEE;none\n" );
    }
}

// self.iw4m_downed: the player is in last stand. OnPlayerDowned sets it too, but the engine
// skips that callback for the down that ends the game.
TrackPlayerDowned()
{
    self endon( "disconnect" );

    for ( ;; )
    {
        self waittill( "player_downed" );
        self.iw4m_downed = true;
    }
}

// self.iw4m_in_match: false while a mid-game joiner waits in spectator, true once spawned.
TrackPlayerSpawned()
{
    self endon( "disconnect" );

    for ( ;; )
    {
        self waittill( "spawned_player" );
        self.iw4m_in_match = true;
        self.iw4m_downed = false;
    }
}

// Whether the player took part in the game that just ended. sessionstate cannot answer that:
// the engine rewrites it for every player when the game ends. It is only the fallback for a
// player no spawn was seen for.
IsPlayerInMatch( player )
{
    if ( IsDefined( player.iw4m_in_match ) )
    {
        return player.iw4m_in_match;
    }

    return !IsDefined( player.sessionstate ) || player.sessionstate != "spectator";
}

/////////////////////////////////////////////////////////
// Waits until a downed player is revived
// Prints a "Player Revived" event to the game log
/////////////////////////////////////////////////////////
WaitForPlayerRevive()
{
    self endon ( "disconnect" );

    for ( ;; )
    {
        // T5 passes the reviver as a parameter to the notify
        self waittill( "player_revived", reviver );
        wasDowned = IsDefined( self.iw4m_downed ) && self.iw4m_downed;
        self.iw4m_downed = false;

        // No reviver and no down: not a revive (Mob of the Dead notifies this when a player
        // leaves afterlife).
        if ( !wasDowned && ( !IsDefined( reviver ) || !IsPlayer( reviver ) ) )
        {
            continue;
        }

        // Self-revive (solo Quick Revive auto): reviver==self. Emit distinct
        // subtype so downstream classification doesn't need to compare guids.
        if ( IsDefined( reviver ) && IsPlayer( reviver ) && reviver == self )
        {
            logPrint( "GSE;ZP;" + BuildPlayerInfoString( self ) + ";revive;self\n" );
        }
        else
        {
            logPrint( "GSE;ZP;" + BuildPlayerInfoString( self ) + ";revive;" + BuildPlayerInfoString( reviver ) + "\n" );
        }
    }
}

/////////////////////////////////////////////////////////
// Waits for the "perk_bought" notify fired by
// _zombiemode_perks::give_perk() whenever a perk is
// acquired. This works on all maps regardless of
// level.perk_bought_func overrides.
/////////////////////////////////////////////////////////
WaitForPerkBought()
{
    self endon( "disconnect" );

    for ( ;; )
    {
        self waittill( "perk_bought", perk );

        logPrint( "GSE;ZP;" + BuildPlayerInfoString( self ) + ";perk;buy;" + perk + ";0\n" );
    }
}

// Normal drops are announced with "powerup_dropped". Some scripted ones (the Der Riese
// teleporter) are not, so a slow scan picks those up.
WaitForPowerupSpawned()
{
    level thread WatchPowerupDropped();

    for ( ;; )
    {
        models = GetEntArray( "script_model", "classname" );

        for ( i = 0; i < models.size; i++ )
        {
            if ( IsDefined( models[i].powerup_name ) && !IsDefined( models[i].iw4m_powerup_watched ) )
            {
                models[i] thread WaitForPowerupGrab();
            }
        }

        wait ( 0.5 );
    }
}

WatchPowerupDropped()
{
    for ( ;; )
    {
        level waittill( "powerup_dropped", powerup );

        if ( IsDefined( powerup ) && !IsDefined( powerup.iw4m_powerup_watched ) )
        {
            powerup thread WaitForPowerupGrab();
        }
    }
}

// The engine stores the player who took the power-up on the entity and keeps it for another
// 0.1s, so there is nothing to work out. Power-ups that zombies pick up, or that a Shangri-La
// monkey steals and drops again, never set it.
WaitForPowerupGrab()
{
    self.iw4m_powerup_watched = true;

    while ( IsDefined( self ) )
    {
        if ( IsDefined( self.power_up_grab_player ) )
        {
            if ( IsPlayer( self.power_up_grab_player ) )
            {
                powerup = "unknown";

                if ( IsDefined( self.powerup_name ) )
                {
                    powerup = self.powerup_name;
                }

                logPrint( "GSE;ZP;" + BuildPlayerInfoString( self.power_up_grab_player ) + ";powerup;grab;" + powerup + "\n" );
            }

            return;
        }

        wait ( 0.05 );
    }
}

/////////////////////////////////////////////////////////
// Waits until the game is over or new round is initalized
// Writes round data to game log
/////////////////////////////////////////////////////////
WaitForRoundChange()
{
    for ( ;; )
    {
        // intermission occurs when "game over" screen appears
        // between_round_over occurs when the next round setup has completed
        result = level waittill_any_return( "intermission", "between_round_over" );

        /#
        println( "WaitForRoundStart TRIGGERED" );
        #/

        isGameOver = IsDefined( result ) && result == "intermission";

        players = get_players();

        for ( i = 0; isGameOver && i < players.size; i++ )
        {
            // they were downed and not revived, so we already printed the event
            if ( ( IsDefined( players[i].is_zombie ) && players[i].is_zombie ) )
            {
                continue;
            }

            // Mid-game joiners still waiting in spectator never played this match.
            if ( !IsPlayerInMatch( players[i] ) )
            {
                continue;
            }

            // game is over so we print out their death
            playerInfo = BuildPlayerInfoString( players[i] );
            logPrint( "GSE;K;" + playerInfo + ";-1;-1;axis;Zombie;default_weapon;0;MOD_MELEE;none\n");
        }

        // IW4MAdmin reads the game log and processes events concurrently.
        // When K (death) and RD (round data) events are emitted in the same
        // server frame, they arrive simultaneously and IW4MAdmin may process
        // the RD event's stat rollup before the K event's death increment,
        // causing Deaths to be missing from match/aggregate totals.
        // This wait ensures the K events are written to the log and processed
        // before RD/RC events arrive.
        wait ( 0.1 );

        PrintPlayerRoundData( isGameOver );

        if ( isGameOver )
        {
            break;
        }

        // Detect special-round type for the round about to begin and emit a
        // GSE;ZW;round_special;<round>;<type> line so IW4MAdmin can flag the round in the
        // breakdown UI and skip Seconds-Per-Horde for round types where the
        // static budget formula doesn't apply (full special rounds replace the
        // regular zombie spawn budget; SPH would render visibly wrong otherwise).
        // T5 maps where these flags exist: dog_round (universal), monkey_round
        // (Ascension Space Monkeys), thief_round (Five Pentagon Thief).
        // flag_exists guards keep us safe on maps that never initialised the flag.
        EmitSpecialRoundIfAny();
    }
}

EmitSpecialRoundIfAny()
{
    // Use IsDefined-based flag checks for cross-game consistency with T4 (which
    // doesn't expose flag_exists()) and to avoid asserting on maps that never
    // initialised the flag (Verruckt has no dogs, Five has no monkeys, etc).
    specialType = "";
    if ( IsDefined( level.flag ) && IsDefined( level.flag[ "dog_round" ] ) && level.flag[ "dog_round" ] )
    {
        specialType = "dog";
    }
    else if ( IsDefined( level.flag ) && IsDefined( level.flag[ "monkey_round" ] ) && level.flag[ "monkey_round" ] )
    {
        specialType = "monkey";
    }
    else if ( IsDefined( level.flag ) && IsDefined( level.flag[ "thief_round" ] ) && level.flag[ "thief_round" ] )
    {
        specialType = "thief";
    }

    if ( specialType != "" )
    {
        logPrint( "GSE;ZW;round_special;" + level.round_number + ";" + specialType + "\n" );
    }
}

//-------------------//
//---- Callbacks ----//
//-------------------//

// T5 actor damage signature matches T4: (eInflictor, eAttacker, iDamage, iDFlags, sMeansOfDeath, sWeapon, vPoint, vDir, sHitLoc, iModelIndex, iTimeOffset)
// See _zm_stats_t6.gsc for the full rationale. A zombie with N health can only take
// N damage; the engine can hand grossly inflated iDamage (splash / environmental, and
// on some special enemies an overflowed ~2^31), so bound by the victim's HP. Falls back
// to level.zombie_health when maxhealth is undefined (special enemies) — that was the
// case leaking past the old maxhealth-only guard.
GetReportedDamageCap()
{
    if ( IsDefined( self.maxhealth ) && self.maxhealth > 0 )
    {
        return self.maxhealth;
    }
    if ( IsDefined( level.zombie_health ) && level.zombie_health > 0 )
    {
        return level.zombie_health;
    }
    return undefined;
}

// Runs the engine's damage handling first, then logs the health the hit actually removed.
// iDamage is the raw hit: the engine's override can scale it, zero it or kill with it, and
// self.health is still the pre-hit value here, so neither can be trusted up front. A lethal
// hit logs nothing: OnActorKilled reports it, so one hit is never counted twice.
OnActorDamage( eInflictor, eAttacker, iDamage, iDFlags, sMeansOfDeath, sWeapon, vPoint, vDir, sHitLoc, iModelIndex, iTimeOffset )
{
    // Read back by OnActorKilled, which runs inside the call below on a lethal hit.
    self.iw4m_health = self.health;

    [[ level.callbackActorDamageOriginal ]]( eInflictor, eAttacker, iDamage, iDFlags, sMeansOfDeath, sWeapon, vPoint, vDir, sHitLoc, iModelIndex, iTimeOffset );

    if ( !IsDefined( self ) || !IsDefined( self.health ) || !IsDefined( self.iw4m_health ) || self.health <= 0 )
    {
        return;
    }

    damage = self.iw4m_health - self.health;
    self.iw4m_health = self.health;

    if ( damage > 0 && ( IsPlayer( eInflictor ) || IsPlayer( eAttacker ) ) )
    {
        attackerInfo = BuildPlayerInfoString( eAttacker );
        if ( IsPlayer( eInflictor ) )
        {
            attackerInfo = BuildPlayerInfoString( eInflictor );
        }

        logPrint( "GSE;AD;" + BuildPlayerInfoString( self ) + ";" + attackerInfo + ";" + sWeapon + ";" + damage + ";" + sMeansOfDeath + ";" + sHitLoc + "\n" );
    }
}

// T5 actor killed signature matches T4: (eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, iTimeOffset)
OnActorKilled( eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, iTimeOffset )
{
    if ( IsPlayer( eInflictor ) || IsPlayer( eAttacker ) || IsPlayer( self ) )
    {
        victimInfo = BuildPlayerInfoString( self );
        attackerInfo = BuildPlayerInfoString( eAttacker );

        if ( IsPlayer( eInflictor ) )
        {
            attackerInfo = BuildPlayerInfoString( eInflictor );
        }

        damage = iDamage;
        cap = self GetReportedDamageCap();
        // The final blow only removes the health that was left (see OnActorDamage).
        if ( IsDefined( self.iw4m_health ) && self.iw4m_health > 0 )
        {
            cap = self.iw4m_health;
        }
        if ( IsDefined( cap ) && damage > cap )
        {
            damage = cap;
        }

        logPrint( "GSE;AK;" + victimInfo + ";" + attackerInfo + ";" + sWeapon + ";" + damage + ";" + sMeansOfDeath + ";" + sHitLoc + "\n" );
    }

    [[ level.callbackActorKilledOriginal ]]( eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, iTimeOffset );
}

// T5 player damage signature matches T4: (eInflictor, eAttacker, iDamage, iDFlags, sMeansOfDeath, sWeapon, vPoint, vDir, sHitLoc, iModelIndex, timeOffset)
// Logs the health the hit actually removed. The engine drops teammate damage and perk or
// last-stand immunities, and rewrites most other amounts, after this callback receives iDamage.
// The original is threaded because it can wait (even forever) on the hit that ends the game.
OnPlayerDamaged( eInflictor, eAttacker, iDamage, iDFlags, sMeansOfDeath, sWeapon, vPoint, vDir, sHitLoc, iModelIndex, iTimeOffset )
{
    healthBefore = self.health;

    self thread [[ level.callbackPlayerDamageOriginal ]]( eInflictor, eAttacker, iDamage, iDFlags, sMeansOfDeath, sWeapon, vPoint, vDir, sHitLoc, iModelIndex, iTimeOffset );

    if ( !IsDefined( self ) || !IsDefined( self.health ) || !IsDefined( healthBefore ) )
    {
        return;
    }

    damage = healthBefore - self.health;

    // Mob of the Dead raises health when a fatal hit sends the player into afterlife.
    if ( damage < 0 )
    {
        damage = iDamage;
        if ( damage > healthBefore )
        {
            damage = healthBefore;
        }
    }

    if ( damage > 0 )
    {
        attackerInfo = BuildPlayerInfoString( eAttacker );
        if ( IsPlayer( eInflictor ) )
        {
            attackerInfo = BuildPlayerInfoString( eInflictor );
        }

        logPrint( "GSE;D;" + BuildPlayerInfoString( self ) + ";" + attackerInfo + ";" + sWeapon + ";" + damage + ";" + sMeansOfDeath + ";" + sHitLoc + "\n" );
    }
}

// T5 laststand signature matches T4: (eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, psOffsetTime, deathAnimDuration)
OnPlayerDowned( eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, psOffsetTime, deathAnimDuration )
{
    // sometimes this callback can be executed multiple times while the player is still downed
    // this struct is set to undefined when they die or get revived
    if ( IsDefined( self.revivetrigger ) )
    {
        return;
    }

    self.iw4m_downed = true;
    logPrint( "GSE;ZP;" + BuildPlayerInfoString( self ) + ";down\n" );

    [[ level.callbackPlayerLastStandOriginal ]]( eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, psOffsetTime, deathAnimDuration );
}

//-----------------//
//---- Helpers ----//
//-----------------//

PrintPlayerRoundData( isGameOver )
{
    // Skip emission entirely if level.round_number is undefined — fires during
    // post-game-over shutdown / exit_level cleanup with no round context. Without
    // this guard, currentRound defaults to 1 and emits a spurious GSE;RC;1 between
    // the legit final RC and ExitLevel (see match 1614).
    if ( !IsDefined( level.round_number ) )
    {
        return;
    }

    players = get_players();
    currentRound = level.round_number;

    for( i = 0; i < players.size; i++ )
	{
        // Skip players who never spawned (e.g. joined mid-game into spectator)
        // to avoid crediting them with starting points they never earned
        // At game over the players who bled out this round still need their final RD, so only
        // joiners who were never in the match are skipped.
        if ( isGameOver )
        {
            if ( !IsPlayerInMatch( players[i] ) )
            {
                continue;
            }
        }
        else if ( IsDefined( players[i].sessionstate ) && players[i].sessionstate == "spectator" )
        {
            continue;
        }

        totalScore = 0;
        currentScore = 0;

        if ( IsDefined ( players[i].score_total ) )
        {
            totalScore = players[i].score_total;
        }

        if ( IsDefined ( players[i].score ) )
        {
            currentScore = players[i].score;
        }

		logPrint( "GSE;RD;" + BuildPlayerInfoString( players[i] ) + ";" + totalScore + ";" + currentScore + ";" + currentRound + ";" + isGameOver + "\n" );
    }

    // Ensure all RD events are processed before RC triggers StartNextRound
    // which clears round states. Without this wait, RC can race ahead of
    // late-arriving RD events due to IW4MAdmin's concurrent event processing.
    wait ( 0.1 );

    setdvar( "sv_iw4m_zm_round", currentRound );
    logPrint( "GSE;RC;" + currentRound + "\n" );
}

/////////////////////////////////////////////////////////
// Economy event hooks — wall buys, box, PaP, doors, traps
// T5 uses entity-based trigger listeners (no level notifies
// for weapon_bought like T6)
/////////////////////////////////////////////////////////

/////////////////////////////////////////////////////////
// T5 Pack-a-Punch — DEBUG INSTRUMENTED BUILD
//
// Mirrors the T4 redesign (notify-driven, lock-first buyer attribution,
// distinct take/timeout outcomes via pap_taken/pap_timeout notifies).
// See _zm_stats_t4.gsc for the design rationale and engine flow notes.
//
// T5 engine reference (`_zombiemode_perks.gsc::vending_weapon_upgrade`):
//   - Trigger targetname: "zombie_vending_upgrade" (same as T4)
//   - Field: self.current_weapon (set after engine accepts buy)
//   - Take notify: self notify("pap_taken")  ~L562
//   - Timeout notify: self notify("pap_timeout")  ~L601
//   - Cost: 5000 hardcoded
//   - Timeout: level.packapunch_timeout = 15s
//
// Same flow as T4 — direct port of the design.
/////////////////////////////////////////////////////////
WaitForPackAPunch()
{
    wait ( 2 );

    triggers = getEntArray( "zombie_vending_upgrade", "targetname" );

    if ( !IsDefined( triggers ) || triggers.size == 0 )
    {
        return;
    }

    for ( i = 0; i < triggers.size; i++ )
    {
        triggers[i].iw4m_pap_buyer = undefined;
        triggers[i].iw4m_pap_buyer_weapon = undefined;
        triggers[i].iw4m_pap_taken_flag = false;
        triggers[i].iw4m_pap_timeout_flag = false;
        triggers[i].iw4m_pap_disconnect_flag = false;

        triggers[i] thread WatchPapOutcome();
        triggers[i] thread WatchPapTriggerForBuyer();
        triggers[i] thread WatchPapTakenFlag();
        triggers[i] thread WatchPapTimeoutFlag();
        triggers[i] thread WatchPapDisconnectFlag();
    }
}

// First-notify-wins. Engine has stale per-iter threads (wait_for_player_to_take,
// wait_for_timeout) that can outlive their iter and fire pap_taken/pap_timeout
// AFTER another notify has already resolved the iter. Ignoring later notifies
// prevents misclassification (e.g., abandon emitted as upgrade when a stale
// take notify fires after timeout cleared the iter).
WatchPapTakenFlag()
{
    for ( ;; )
    {
        self waittill( "pap_taken" );
        if ( self.iw4m_pap_taken_flag || self.iw4m_pap_timeout_flag || self.iw4m_pap_disconnect_flag )
        {
            continue;
        }
        self.iw4m_pap_taken_flag = true;
    }
}

WatchPapTimeoutFlag()
{
    for ( ;; )
    {
        self waittill( "pap_timeout" );
        if ( self.iw4m_pap_taken_flag || self.iw4m_pap_timeout_flag || self.iw4m_pap_disconnect_flag )
        {
            continue;
        }
        self.iw4m_pap_timeout_flag = true;
    }
}

// T5 engine does NOT emit pap_player_disconnected (T6/T7's _zm_perks.gsc does;
// T5's _zombiemode_perks.gsc has no equivalent). We synthesise it via the
// WatchPapBuyerDisconnect helper threaded at lock time — watches the buyer's
// engine "disconnect" notify and re-emits as "pap_player_disconnected" on the
// trigger. Lets the rest of the pattern stay aligned with T6/T7 verbatim.
WatchPapDisconnectFlag()
{
    for ( ;; )
    {
        self waittill( "pap_player_disconnected" );
        if ( self.iw4m_pap_taken_flag || self.iw4m_pap_timeout_flag || self.iw4m_pap_disconnect_flag )
        {
            continue;
        }
        self.iw4m_pap_disconnect_flag = true;
    }
}

WatchPapBuyerDisconnect()
{
    self endon( "pap_taken" );
    self endon( "pap_timeout" );

    buyer = self.iw4m_pap_buyer;
    if ( !IsDefined( buyer ) || !IsPlayer( buyer ) )
    {
        return;
    }

    buyer waittill( "disconnect" );
    self notify( "pap_player_disconnected" );
}

WatchPapTriggerForBuyer()
{
    for ( ;; )
    {
        self waittill( "trigger", who );

        if ( IsDefined( self.iw4m_pap_buyer ) )
        {
            continue;
        }
        if ( !IsDefined( who ) || !IsPlayer( who ) )
        {
            continue;
        }

        // Phase2 path: engine already accepted a buy (current_weapon set).
        // The buyer is the player whose weapon engine just took — their
        // GetCurrentWeapon() is now empty/none. Late F-pressers in phase2
        // still hold their own weapon, so this discriminates cleanly.
        // Lock immediately with engine's current_weapon as authority; skip
        // verify (engine already accepted). Without this path, scheduler
        // ordering that runs the engine handler before ours causes legit
        // buyers to be rejected as phase2 late-pressers, dropping the emit.
        if ( IsDefined( self.current_weapon ) && self.current_weapon != "" )
        {
            buyerWeapon = who GetCurrentWeapon();
            if ( IsDefined( buyerWeapon ) && buyerWeapon != "" && buyerWeapon != "none" )
            {
                continue;
            }
            self.iw4m_pap_buyer = who;
            self.iw4m_pap_buyer_weapon = self.current_weapon;
            self thread WatchPapBuyerDisconnect();
            continue;
        }

        // Phase1 path: engine hasn't accepted yet. Replicate engine gates
        // (score, upgradeable weapon) so we don't lock on rejected presses.
        price = 5000;
        if ( IsDefined( self.cost ) )
        {
            price = self.cost;
        }

        if ( !IsDefined( who.score ) || who.score < price )
        {
            continue;
        }

        // T5 weapons have _zm suffix; upgrade variant is at
        // level.zombie_weapons[weapon].upgrade_name (NOT weapon + "_upgraded"
        // — that produces "weapon_zm_upgraded" vs real "weapon_upgraded_zm").
        weapon = who GetCurrentWeapon();
        if ( weapon == "microwavegun_zm" )
        {
            // The engine upgrades the Wave Gun through its dual-wield form.
            weapon = "microwavegundw_zm";
        }
        if ( weapon == "" || weapon == "none" )
        {
            continue;
        }
        if ( !IsDefined( level.zombie_weapons ) || !IsDefined( level.zombie_weapons[weapon] ) )
        {
            continue;
        }
        if ( !IsDefined( level.zombie_weapons[weapon].upgrade_name ) )
        {
            continue;
        }

        self.iw4m_pap_buyer = who;
        self.iw4m_pap_buyer_weapon = weapon;
        self thread WatchPapBuyerDisconnect();

        // Verify engine actually accepted; unlock otherwise. Handles engine-side
        // gates we don't replicate (laststand, throwing grenade, switching).
        self thread VerifyPapBuyerLock();
    }
}

VerifyPapBuyerLock()
{
    // Poll for engine acceptance up to 2s. Single 0.25s wait was too short on
    // T6 (engine sometimes delays setting self.current_weapon past 0.25s,
    // unlocking legit buyer → later stale F-press re-locks wrong weapon →
    // false mismatch → skipped emit). Polling fix is identical across
    // T4/T5/T6 even though only T6 was observed failing — defensive
    // consistency.
    timeoutMs = 2000;
    pollMs = 50;
    elapsedMs = 0;
    while ( elapsedMs < timeoutMs )
    {
        if ( IsDefined( self.current_weapon ) && self.current_weapon != "" )
        {
            return;
        }
        wait ( 0.05 );
        elapsedMs = elapsedMs + pollMs;
    }

    if ( IsDefined( self.iw4m_pap_buyer ) )
    {
        self.iw4m_pap_buyer = undefined;
        self.iw4m_pap_buyer_weapon = undefined;
    }
}

WatchPapOutcome()
{
    for ( ;; )
    {
        // Reset per-iter state
        self.iw4m_pap_taken_flag = false;
        self.iw4m_pap_timeout_flag = false;
        self.iw4m_pap_disconnect_flag = false;
        self.iw4m_pap_buyer = undefined;
        self.iw4m_pap_buyer_weapon = undefined;

        // Phase 1: wait for engine to accept a buy (current_weapon set).
        while ( !IsDefined( self.current_weapon ) || self.current_weapon == "" )
        {
            wait ( 0.05 );
        }

        oldWeapon = self.current_weapon;

        // Read now: a bonfire sale (1000) can start or end before the weapon is taken.
        cost = 5000;
        if ( IsDefined( self.cost ) )
        {
            cost = self.cost;
        }

        // Phase 2: wait for iter boundary. Boundary = current_weapon changes
        // (clears OR engine immediately starts a new iter with a different
        // weapon in the same frame our poll would otherwise miss). Detecting
        // weapon-change as an exit prevents losing back-to-back iters when
        // engine clears + re-sets within one 50ms poll window.
        while ( IsDefined( self.current_weapon ) && self.current_weapon == oldWeapon )
        {
            wait ( 0.05 );
        }

        // Disconnect short-circuits emission (no player to credit).
        if ( self.iw4m_pap_disconnect_flag )
        {
            continue;
        }

        // Resolve outcome from notify flags.
        isTaken = self.iw4m_pap_taken_flag;
        isTimeout = self.iw4m_pap_timeout_flag;

        // Emit policy: engine_weapon (oldWeapon) is authoritative for what got
        // upgraded/abandoned. Locked buyer is best-effort attribution. Lock-vs-
        // engine weapon mismatch happens when player switches weapons between
        // F-presses or when scheduler ordering causes our lock to fire after
        // engine commits — engine's choice wins. Skip emission only when no
        // buyer was ever locked.
        if ( !IsDefined( self.iw4m_pap_buyer ) || !IsPlayer( self.iw4m_pap_buyer ) )
        {
            continue;
        }

        if ( isTaken )
        {
            newWeapon = oldWeapon + "_upgraded";
            if ( IsDefined( level.zombie_weapons ) && IsDefined( level.zombie_weapons[oldWeapon] ) && IsDefined( level.zombie_weapons[oldWeapon].upgrade_name ) )
            {
                newWeapon = level.zombie_weapons[oldWeapon].upgrade_name;
            }
            logPrint( "GSE;ZP;" + BuildPlayerInfoString( self.iw4m_pap_buyer ) + ";weapon;upgrade;" + oldWeapon + ";" + newWeapon + ";" + cost + "\n" );
        }
        else if ( isTimeout )
        {
            logPrint( "GSE;ZP;" + BuildPlayerInfoString( self.iw4m_pap_buyer ) + ";weapon;abandon;" + oldWeapon + ";" + cost + "\n" );
        }
    }
}

WaitForWeaponPurchases()
{
    wait ( 2 );

    triggers = getEntArray( "weapon_upgrade", "targetname" );

    level thread TrackPlayerWeaponSnapshots();

    for ( i = 0; i < triggers.size; i++ )
    {
        triggers[i] thread WatchWeaponPurchase();
    }
}

// Keeps a recent copy of every player's weapon list. WatchWeaponPurchase reads it at wake
// time as the "before" state: when the engine's weapon_spawn_think runs first on the same
// trigger notify the weapon has already been given, so the live inventory cannot tell a
// purchase from an ammo refill.
TrackPlayerWeaponSnapshots()
{
    level endon( "intermission" );

    for ( ;; )
    {
        players = get_players();

        for ( i = 0; i < players.size; i++ )
        {
            players[i].iw4m_weapons_snapshot = players[i] GetWeaponsList();
        }

        wait ( 0.25 );
    }
}

// Upgraded variant as registered by the map (_zombiemode_weapons.gsc has_weapon_or_upgrade).
GetUpgradedWeaponName( weaponName )
{
    if ( IsDefined( level.zombie_weapons ) && IsDefined( level.zombie_weapons[weaponName] ) && IsDefined( level.zombie_weapons[weaponName].upgrade_name ) )
    {
        return level.zombie_weapons[weaponName].upgrade_name;
    }

    return undefined;
}

PlayerHasWeaponOrUpgrade( player, weaponName )
{
    if ( player HasWeapon( weaponName ) )
    {
        return true;
    }

    upgradedName = GetUpgradedWeaponName( weaponName );
    return IsDefined( upgradedName ) && player HasWeapon( upgradedName );
}

WeaponListHasWeaponOrUpgrade( weapons, weaponName )
{
    if ( !IsDefined( weapons ) )
    {
        return false;
    }

    upgradedName = GetUpgradedWeaponName( weaponName );

    for ( i = 0; i < weapons.size; i++ )
    {
        if ( weapons[i] == weaponName || ( IsDefined( upgradedName ) && weapons[i] == upgradedName ) )
        {
            return true;
        }
    }

    return false;
}

WatchWeaponPurchase()
{
    for ( ;; )
    {
        self waittill( "trigger", player );

        if ( !IsDefined( player ) || !IsPlayer( player ) )
        {
            continue;
        }

        if ( !IsDefined( self.zombie_weapon_upgrade ) )
        {
            continue;
        }

        weaponName = self.zombie_weapon_upgrade;

        // Cost stored in level.zombie_weapons table, with zombie_cost as fallback
        cost = 0;
        if ( IsDefined( level.zombie_weapons ) )
        {
            if ( IsDefined( level.zombie_weapons[weaponName] ) )
            {
                if ( IsDefined( level.zombie_weapons[weaponName].cost ) )
                {
                    cost = level.zombie_weapons[weaponName].cost;
                }
            }
        }
        else if ( IsDefined( self.zombie_cost ) )
        {
            cost = self.zombie_cost;
        }

        // The engine charges the weapon price only when the player owns neither the weapon
        // nor its upgrade; otherwise the press buys ammo (or is rejected). Ownership before
        // the press comes from the snapshot; after the frame the engine has given the
        // weapon if, and only if, this was a weapon purchase.
        ownedBefore = WeaponListHasWeaponOrUpgrade( player.iw4m_weapons_snapshot, weaponName );
        waittillframeend;

        if ( ownedBefore || !IsDefined( player ) )
        {
            continue;
        }

        if ( !PlayerHasWeaponOrUpgrade( player, weaponName ) )
        {
            continue;
        }

        logPrint( "GSE;ZP;" + BuildPlayerInfoString( player ) + ";weapon;buy;" + weaponName + ";" + cost + "\n" );

        // Another press before the next snapshot must not count as a second purchase.
        player.iw4m_weapons_snapshot = player GetWeaponsList();
    }
}

WaitForDoorPurchases()
{
    wait ( 2 );

    doors = getEntArray( "zombie_door", "targetname" );
    debris = getEntArray( "zombie_debris", "targetname" );

    for ( i = 0; i < doors.size; i++ )
    {
        doors[i] thread WatchDoorPurchase();
    }

    for ( i = 0; i < debris.size; i++ )
    {
        debris[i] thread WatchDoorPurchase();
    }

    // Moon's airlocks have their own buy script (zombie_moon_utility.gsc).
    airlocks = getEntArray( "zombie_airlock_buy", "targetname" );

    for ( i = 0; i < airlocks.size; i++ )
    {
        airlocks[i] thread WatchAirlockOpened();
        airlocks[i] thread WatchAirlockPurchase();
    }
}

WatchAirlockOpened()
{
    self waittill( "door_opened" );
    self.iw4m_airlock_opened_time = gettime();
}

// A purchase opens the airlock in the same frame as the press. A hacked one opens without a press.
WatchAirlockPurchase()
{
    for ( ;; )
    {
        self waittill( "trigger", player );
        waittillframeend;

        if ( !IsDefined( self.iw4m_airlock_opened_time ) )
        {
            continue;
        }

        if ( self.iw4m_airlock_opened_time == gettime() && IsDefined( player ) && IsPlayer( player ) )
        {
            cost = 1000;
            if ( IsDefined( self.zombie_cost ) )
            {
                cost = self.zombie_cost;
            }

            logPrint( "GSE;ZP;" + BuildPlayerInfoString( player ) + ";door;buy;" + cost + "\n" );
        }

        return;
    }
}

// Door/debris triggers fire on every touch and every press, and the engine's door_buy /
// debris_think (_zombiemode_blockers.gsc) wakes on the same "trigger" notify in no
// guaranteed order relative to this thread. So nothing is decided at wake time: after
// waittillframeend the engine has either charged the player or not, and a purchase is
// recognised by its persistent side effect (DoorPurchaseCommitted). The watcher keeps
// listening until a purchase is seen, and each door (shared target) is credited once.
WatchDoorPurchase()
{
    // Power-opened doors are never bought ("electric_buyable_door" is, and stays watched).
    if ( IsDefined( self.script_noteworthy ) && self.script_noteworthy == "electric_door" )
    {
        return;
    }

    cost = 1000;
    if ( IsDefined( self.zombie_cost ) )
    {
        cost = self.zombie_cost;
    }

    doorKey = self.target;
    doorParts = self.doors;

    for ( ;; )
    {
        self waittill( "trigger", player );

        // The engine ignores touches; only a use press can buy.
        if ( !IsDefined( player ) || !IsPlayer( player ) || !player UseButtonPressed() )
        {
            continue;
        }

        scoreAtWake = player.score;
        waittillframeend;

        // A removed trigger with no recognisable purchase ends the watcher.
        if ( !IsDefined( player ) )
        {
            if ( !IsDefined( self ) )
            {
                return;
            }

            continue;
        }

        if ( !DoorPurchaseCommitted( self, doorParts, player, scoreAtWake, cost ) )
        {
            continue;
        }

        if ( IsDefined( doorKey ) )
        {
            if ( !IsDefined( level.iw4m_doors_logged ) )
            {
                level.iw4m_doors_logged = [];
            }

            if ( IsDefined( level.iw4m_doors_logged[doorKey] ) )
            {
                return;
            }

            level.iw4m_doors_logged[doorKey] = true;
        }

        logPrint( "GSE;ZP;" + BuildPlayerInfoString( player ) + ";door;buy;" + cost + "\n" );
        return;
    }
}

// True when the engine charged for this door/debris during the frame that just ended.
DoorPurchaseCommitted( trig, doorParts, player, scoreAtWake, cost )
{
    // debris_think deletes every trigger of the blocker in the same frame as the charge.
    if ( !IsDefined( trig ) )
    {
        return true;
    }

    // door_opened -> door_activate marks the first door part moving in the same frame as
    // the charge (delay/kill-counter doors open later and fall through to the score check).
    if ( IsDefined( doorParts ) && doorParts.size > 0 && IsDefined( doorParts[0] ) && IsDefined( doorParts[0].door_moving ) )
    {
        return true;
    }

    // Otherwise the charge is only visible when this thread woke before the engine's, as a
    // drop of the full cost within this frame.
    return IsDefined( player ) && IsDefined( scoreAtWake ) && IsDefined( player.score ) && player.score <= scoreAtWake - cost;
}

/////////////////////////////////////////////////////////
// T5 Mystery Box Detection (Kino-style chests + Der-Riese-derived
// custom maps).
//
// Engine reference: `_zombiemode_weapons.gsc` from the T5 ZM scripts.
// Key entities/state:
//   - Chest trigger: targetname "treasure_chest_use"
//   - self.chest_origin: pre-cached on the chest at init (L948 ref).
//     Holds .weapon_string which cycles during randomization, then is
//     cleared by the engine at L2227.
//   - self.chest_user: assigned BEFORE randomization on T5 (L1124/1131,
//     unlike T4 which sets it AFTER), cleared at L1296. The pre-anim
//     assignment gives a wider window than T4 — chest_user is reliably
//     observable at randomization_done time on the normal grab path.
//   - self.timedOut: false at top of every iter (L1156), true on 12s
//     no-grab timeout (L1242). Used as the per-chest "is Der-Riese-
//     -style chest" discriminator (no map-name check) for tier-3
//     resolution gating.
//   - chest_origin "randomization_done" notify (L2145): emitted once per
//     iter after the spin completes, with weapon_string already final.
//     We use this as the iter-start signal.
//   - chest_origin "box_spin_done" notify (L2228): emitted at the end of
//     treasure_chest_weapon_spawn after grab/timeout/teddy. Used as the
//     iter-end signal. self.timedOut is safe to read here because the
//     engine then does `wait 3` at L1286 before resetting it.
//   - level "weapon_fly_away_start" notify (L2150): fires on the teddy
//     path ~0.5s after randomization_done.
//
// Why notify-driven instead of polling: the original polling design
// conflated multiple engine box iterations into one detection during
// F-spam (chest_user transitioned undefined→defined inside one poll
// interval). Each engine pull emits exactly one randomization_done +
// one box_spin_done, so notify boundaries give 1:1 mapping.
//
// 3-tier user resolution (same shape as T4):
//   1. capturedUser snapshotted at randomization_done resume
//   2. live self.chest_user at box_spin_done resume
//   3. self.iw4m_box_last_trigger (parallel waittill ground truth)
//      — gated on IsDefined(self.timedOut)
// Tier 3 is what catches teddy attribution: the engine drops from L2145
// → L1296 in one frame on the teddy path (no yield), so chest_user has
// already been cleared by the time we resume — both tier 1 and tier 2
// miss. The trigger waittill captured the buyer earlier.
//
// Teddy bears: emit `box;teddy;{cost}` matching T6's shape. weapon_string
// is set undefined by the engine at L2123 before randomization_done, so
// no weapon name is reported.
//
// Per-chest state:
//   - self.iw4m_box_teddy_marker    — set by suppression, consumed at
//     box_spin_done
//   - self.iw4m_box_in_late_phase   — true between rand_done and iter
//     end; suppression only marks chests with this flag
//   - self.iw4m_box_last_trigger    — parallel trigger capture, cleared
//     at iter end
//
// T5 GSC quirk: do NOT rely on short-circuit `IsDefined(x) && x` —
// nested ifs throughout.
/////////////////////////////////////////////////////////
WaitForMysteryBox()
{
    wait ( 5 );

    chests = getEntArray( "treasure_chest_use", "targetname" );

    if ( !IsDefined( chests ) )
    {
        return;
    }

    if ( chests.size == 0 )
    {
        return;
    }

    for ( i = 0; i < chests.size; i++ )
    {
        chests[i].iw4m_box_teddy_marker = false;
        chests[i].iw4m_box_in_late_phase = false;

        chests[i] thread WatchBoxOutcome();
        chests[i] thread WatchBoxTriggerForBuyer();
    }
}

/////////////////////////////////////////////////////////
// Teddy bear suppression — same scoping rule as T4: only mark chests
// flagged as iw4m_box_in_late_phase, otherwise level-scoped marking
// bleeds across iterations.
/////////////////////////////////////////////////////////
WaitForBoxTeddySuppression()
{
    wait ( 5 );
    for ( ;; )
    {
        level waittill( "weapon_fly_away_start" );

        chests = getEntArray( "treasure_chest_use", "targetname" );
        if ( !IsDefined( chests ) )
        {
            continue;
        }
        if ( chests.size == 0 )
        {
            continue;
        }

        for ( k = 0; k < chests.size; k++ )
        {
            if ( IsDefined( chests[k].iw4m_box_in_late_phase ) )
            {
                if ( chests[k].iw4m_box_in_late_phase )
                {
                    chests[k].iw4m_box_teddy_marker = true;
                }
            }
        }
    }
}

/////////////////////////////////////////////////////////
// Parallel ground-truth capture of who pressed USE on the chest.
//
// Multiple GSC threads can waittill the same notify and all resume,
// so this peacefully co-exists with treasure_chest_think's two
// waittills (BUY at L1080, GRAB at L1201).
//
// Lock-on-first-valid-press: record only the FIRST trigger of an
// iteration that comes from a player who could afford the buy, then
// ignore every subsequent press until iter end clears the lock. This
// is the buyer because the engine enforces buyer-only-can-grab
// (treasure_chest_think rejects "trigger" from non-buyers). The
// buyer's own GRAB press fires trigger again but they're already
// locked so it's a noop. Without the lock, in multi-player F-spam,
// another player's noise press would overwrite the real buyer.
//
// Affordability gate: replicates the engine's own score check so a
// player pressing F with insufficient funds doesn't lock attribution.
/////////////////////////////////////////////////////////
WatchBoxTriggerForBuyer()
{
    for ( ;; )
    {
        self waittill( "trigger", who );

        if ( IsDefined( self.iw4m_box_last_trigger ) )
        {
            continue;
        }
        if ( !IsDefined( who ) || !IsPlayer( who ) )
        {
            continue;
        }

        cost = 950;
        if ( IsDefined( level.zombie_treasure_chest_cost ) )
        {
            cost = level.zombie_treasure_chest_cost;
        }
        else if ( IsDefined( self.zombie_cost ) )
        {
            cost = self.zombie_cost;
        }

        if ( !IsDefined( who.score ) || who.score < cost )
        {
            continue;
        }

        self.iw4m_box_last_trigger = who;
    }
}

WatchBoxOutcome()
{
    if ( !IsDefined( self.chest_origin ) )
    {
        return;
    }

    for ( ;; )
    {
        // Iter starts when the engine signals randomization is done.
        self.chest_origin waittill( "randomization_done" );

        // Read now: a fire sale can end while the weapon is on offer.
        cost = 950;
        if ( IsDefined( level.zombie_treasure_chest_cost ) )
        {
            cost = level.zombie_treasure_chest_cost;
        }
        else if ( IsDefined( self.zombie_cost ) )
        {
            cost = self.zombie_cost;
        }

        // Mark for teddy suppression scoping. Cleared at iter end.
        self.iw4m_box_in_late_phase = true;

        // Snapshot weapon + buyer immediately. weapon_string is undefined
        // on the teddy path (engine clears it at L2123 BEFORE rand_done).
        // chest_user may also be undefined on teddy because the engine
        // drops L2145 → L1296 in one frame without yielding — that's why
        // tier-3 trigger fallback is required for teddy attribution.
        weaponName = "undef";
        if ( IsDefined( self.chest_origin.weapon_string ) )
        {
            weaponName = self.chest_origin.weapon_string;
        }

        capturedUser = undefined;
        if ( IsDefined( self.chest_user ) )
        {
            if ( IsPlayer( self.chest_user ) )
            {
                capturedUser = self.chest_user;
            }
        }

        // Wait for outcome.
        self.chest_origin waittill( "box_spin_done" );

        // Safe to read final state — engine sleeps `wait 3` at L1286
        // before resetting timedOut for the next iter.
        timedOutDefined = 0;
        timedOutValue = false;
        if ( IsDefined( self.timedOut ) )
        {
            timedOutDefined = 1;
            if ( self.timedOut )
            {
                timedOutValue = true;
            }
        }

        isTeddy = false;
        if ( IsDefined( self.iw4m_box_teddy_marker ) )
        {
            if ( self.iw4m_box_teddy_marker )
            {
                isTeddy = true;
            }
        }
        self.iw4m_box_teddy_marker = false;

        // 3-tier user resolution.
        user = capturedUser;
        if ( !IsDefined( user ) )
        {
            if ( IsDefined( self.chest_user ) )
            {
                if ( IsPlayer( self.chest_user ) )
                {
                    user = self.chest_user;
                }
            }
        }
        if ( !IsDefined( user ) )
        {
            if ( timedOutDefined == 1 )
            {
                if ( IsDefined( self.iw4m_box_last_trigger ) )
                {
                    if ( IsPlayer( self.iw4m_box_last_trigger ) )
                    {
                        user = self.iw4m_box_last_trigger;
                    }
                }
            }
        }

        if ( IsDefined( user ) )
        {
            if ( isTeddy )
            {
                logPrint( "GSE;ZP;" + BuildPlayerInfoString( user ) + ";box;teddy;" + cost + "\n" );
            }
            else if ( timedOutValue )
            {
                logPrint( "GSE;ZP;" + BuildPlayerInfoString( user ) + ";box;pass;" + weaponName + ";" + cost + "\n" );
            }
            else
            {
                logPrint( "GSE;ZP;" + BuildPlayerInfoString( user ) + ";box;take;" + weaponName + ";" + cost + "\n" );
            }
        }

        // Per-iter cleanup.
        self.iw4m_box_last_trigger = undefined;
        self.iw4m_box_in_late_phase = false;
    }
}

WaitForTrapActivations()
{
    wait ( 2 );

    // Shared trap script (_zombiemode_traps.gsc): the use triggers are separate from the trap.
    traps = getEntArray( "zombie_trap", "targetname" );

    for ( i = 0; i < traps.size; i++ )
    {
        if ( !IsDefined( traps[i]._trap_use_trigs ) )
        {
            continue;
        }

        trapType = "trap";
        if ( IsDefined( traps[i].script_noteworthy ) )
        {
            trapType = traps[i].script_noteworthy;
        }

        for ( t = 0; t < traps[i]._trap_use_trigs.size; t++ )
        {
            traps[i]._trap_use_trigs[t] thread WatchTrapUseTrigger( traps[i], trapType );
        }
    }

    // The World at War maps have their own trap scripts.
    WatchTrapTriggers( "warehouse_electric_trap", "electric" );
    WatchTrapTriggers( "wuen_electric_trap", "electric" );
    WatchTrapTriggers( "bridge_electric_trap", "electric" );
    WatchTrapTriggers( "gas_access", "electric" );
    WatchTrapTriggers( "elec_trap_trig", "electric" );
    WatchTrapTriggers( "pendulum_buy_trigger", "pendulum" );
}

WatchTrapTriggers( targetname, trapType )
{
    trigs = getEntArray( targetname, "targetname" );

    for ( i = 0; i < trigs.size; i++ )
    {
        trigs[i] thread WatchTrapUseTrigger( undefined, trapType );
    }
}

// The player who starts a trap is the one whose press on a use trigger flips the trap's own
// in-use state in the same frame. `owner` holds that state.
WatchTrapUseTrigger( owner, trapType )
{
    for ( ;; )
    {
        self waittill( "trigger", player );

        // The engine's handler may run before or after this thread on the same notify.
        waittillframeend;

        if ( !IsDefined( self ) )
        {
            return;
        }

        if ( !IsDefined( player ) || !IsPlayer( player ) )
        {
            continue;
        }

        stateOwner = owner;
        if ( !IsDefined( stateOwner ) )
        {
            stateOwner = TrapStateOwner( self );
        }

        // Presses while it runs or cools down see it in use too; credit each start once.
        if ( !IsDefined( stateOwner ) || !TrapInUse( stateOwner ) || IsDefined( stateOwner.iw4m_trap_credited ) )
        {
            continue;
        }

        stateOwner.iw4m_trap_credited = true;
        stateOwner thread ClearTrapCreditWhenIdle();

        cost = 1000;
        if ( IsDefined( stateOwner.zombie_cost ) )
        {
            cost = stateOwner.zombie_cost;
        }
        else if ( IsDefined( self.zombie_cost ) )
        {
            cost = self.zombie_cost;
        }

        logPrint( "GSE;ZP;" + BuildPlayerInfoString( player ) + ";trap;activate;" + trapType + ";" + cost + "\n" );
    }
}

TrapInUse( owner )
{
    if ( IsDefined( owner._trap_in_use ) )
    {
        return owner._trap_in_use;
    }

    return IsDefined( owner.in_use ) && owner.in_use;
}

// Traps outside the shared trap script keep the state on the damage trigger
// (Der Riese) or on the use trigger itself (Verruckt and Shi No Numa).
TrapStateOwner( trig )
{
    if ( IsDefined( trig.zombie_dmg_trig ) && IsDefined( trig.zombie_dmg_trig.in_use ) )
    {
        return trig.zombie_dmg_trig;
    }

    if ( IsDefined( trig.in_use ) )
    {
        return trig;
    }

    return undefined;
}

ClearTrapCreditWhenIdle()
{
    while ( IsDefined( self ) && TrapInUse( self ) )
    {
        wait ( 0.1 );
    }

    if ( IsDefined( self ) )
    {
        self.iw4m_trap_credited = undefined;
    }
}

/////////////////////////////////////////////////////////
// T5 Auto Turret Detection
//
// Used on: Kino, Ascension, Call of the Dead, Five.
// Separate system from zombie_trap — uses _zombiemode_auto_turret module.
// Entities: script_noteworthy = "auto_turret_trigger"
// State: self.turret_active (true when active, false on cooldown)
// Cost: level.auto_turret_cost (default 1500)
/////////////////////////////////////////////////////////
WaitForAutoTurrets()
{
    wait ( 2 );

    if ( !IsDefined( level.auto_turret_array ) )
    {
        return;
    }

    for ( i = 0; i < level.auto_turret_array.size; i++ )
    {
        level.auto_turret_array[i] thread WatchAutoTurret();
    }
}

WatchAutoTurret()
{
    cost = 1500;
    if ( IsDefined( level.auto_turret_cost ) )
    {
        cost = level.auto_turret_cost;
    }

    for ( ;; )
    {
        // Poll for turret_active going true (set on purchase)
        while ( true )
        {
            if ( IsDefined( self.turret_active ) )
            {
                if ( self.turret_active )
                {
                    break;
                }
            }
            wait ( 0.2 );
        }

        // Find nearest player
        players = get_players();
        closest = undefined;
        closestDist = 99999;

        for ( i = 0; i < players.size; i++ )
        {
            if ( !IsAlive( players[i] ) )
            {
                continue;
            }

            dist = distance( players[i].origin, self.origin );
            if ( dist < closestDist )
            {
                closestDist = dist;
                closest = players[i];
            }
        }

        if ( IsDefined( closest ) )
        {
            logPrint( "GSE;ZP;" + BuildPlayerInfoString( closest ) + ";trap;activate;turret;" + cost + "\n" );
        }

        // Wait for turret to deactivate before re-polling
        while ( true )
        {
            if ( IsDefined( self.turret_active ) )
            {
                if ( !self.turret_active )
                {
                    break;
                }
            }
            wait ( 1 );
        }
    }
}

//-----------------------//
//---- Utility/Infra ----//
//-----------------------//

// The log line format is ';'-separated and the name is the only free-text field, so a separator
// inside a player's name would shift every field after it. Replace it.
SanitizeLogField( value )
{
    // Runs for every hit; almost no name contains one.
    if ( !IsSubStr( value, ";" ) )
    {
        return value;
    }

    result = "";
    for ( i = 0; i < value.size; i++ )
    {
        c = value[i];
        if ( c == ";" )
        {
            c = "_";
        }
        result = result + c;
    }
    return result;
}

BuildPlayerInfoString( entity )
{
    if ( IsPlayer( entity ) )
    {
        guid = entity getGuid();
        clientNumber = entity getEntityNumber();
        team = entity.team;

        // An engine field; guard it like name so a connecting-but-unspawned joiner can't
        // throw on the concat below and kill the calling thread.
        if ( !IsDefined( team ) )
        {
            team = "none";
        }

        name = entity.playername;

        if ( !IsDefined( name ) )
        {
            name = "null";
        }

        name = SanitizeLogField( name );

        return guid + ";" + clientNumber + ";" + team + ";" + name;
    }

    return "-1;-1;axis;Zombie";
}

/////////////////////////////////////////////////////////
// Easter Egg main quest detection.
//
// Each T5 map with a "main" sidequest has a level notify fired when the
// quest reaches its terminal state. Ascension is the exception — its
// terminal is a flag (`weapons_combined`), not a notify, so its canonical
// emission lives inside HookAscensionCasimir below alongside the per-step
// flag watchers (single source of truth for the same flag).
//
// Reference: pulled from t5-scripts-main per-map *_sq.gsc / *_achievement.gsc.
// Custom maps / Five / Kino / Verruckt / Nacht / Shi No / Dead Ops have no
// main EE → silently no-op (debug log records "no watcher configured").
/////////////////////////////////////////////////////////
WaitForEasterEggComplete()
{
    level endon( "intermission" );

    notifyName = "";
    switch ( level.script )
    {
        case "zombie_coast":  notifyName = "coast_easter_egg_achieved";        break;  // Call of the Dead
        case "zombie_temple": notifyName = "temple_sidequest_achieved";        break;  // Shangri-La
        case "zombie_moon":   notifyName = "moon_sidequest_big_bang_achieved"; break;  // Moon
        // zombie_cosmodrome: terminal is a flag, handled in HookAscensionCasimir.
        default:
            logprint( "[ZM-EE] No EE watcher configured for map=" + level.script + "\n" );
            return;
    }

    logprint( "[ZM-EE] Watcher armed: map=" + level.script + " notify=" + notifyName + "\n" );

    level waittill( notifyName );

    if ( IsDefined( level.iw4m_ee_fired ) && level.iw4m_ee_fired )
    {
        logprint( "[ZM-EE] Suppressed re-emit on map=" + level.script + " (already fired)\n" );
        return;
    }
    level.iw4m_ee_fired = true;

    roundStr = "?";
    if ( IsDefined( level.round_number ) ) { roundStr = "" + level.round_number; }
    logprint( "[ZM-EE] EE complete fired for map=" + level.script + " round=" + roundStr + "\n" );
    logprint( "GSE;ZW;easter_egg;complete;" + level.script + "\n" );
}

/////////////////////////////////////////////////////////
// Easter Egg STEP detection — song-egg progression.
//
// T5 stock song-EE pattern is uniform across maps: N entities share a
// single targetname; each emits "trigger" on USE (press F); a stock
// per-map *_amb.gsc handler increments a level counter and fires
// change_zombie_music("egg") at counter==N. We hook the same trigger
// notify in parallel — broadcast, so we don't interfere with stock
// counter logic — and emit one step per entity.
//
//   • Kino der Toten (zombie_theater)  — `meteor_egg_trigger` × 3
//   • Five           (zombie_pentagon) — `secret_phone_trig`  × 3
//
// All paths gate on first-player-connect: dedicated servers may pause
// level-time when no players are connected, so subsequent waits behave
// normally only after someone joins.
//
// Within a map, step number reflects iteration order from getentarray
// (stable per spawn) — not a physical mapping. From a "did they hit
// all N" perspective this is irrelevant.
//
// Custom maps that don't use these entity names silently no-op.
/////////////////////////////////////////////////////////
WaitForEasterEggSteps()
{
    level endon( "intermission" );

    while ( getplayers().size == 0 )
    {
        wait ( 1 );
    }

    switch ( level.script )
    {
        case "zombie_theater":    HookT5SongTriggers( "meteor_egg_trigger", "t5_kn_meteor" ); return;
        case "zombie_pentagon":   HookT5SongTriggers( "secret_phone_trig",  "t5_fv_phone"  ); return;
        case "zombie_cosmodrome": HookAscension();                                            return;
        case "zombie_coast":      HookCallOfDead();                                           return;
        case "zombie_temple":     HookShangriLa();                                            return;
        case "zombie_moon":       HookMoon();                                                 return;
        default:
            logprint( "[ZM-EE] No step watcher configured for map=" + level.script + "\n" );
            return;
    }
}

// Generic T5 song-EE hook — N USE-triggers sharing one targetname, each
// fires "trigger" on press. stepKeyPrefix gets _<1-based index> appended.
HookT5SongTriggers( targetName, stepKeyPrefix )
{
    level endon( "intermission" );

    // Poll for the entity batch — stock _amb scripts thread their setup with
    // a leading wait, so triggers may not exist yet at our level-init time.
    // 30s ceiling is well past stock init.
    triggers = undefined;
    for ( attempt = 0; attempt < 30; attempt++ )
    {
        triggers = getentarray( targetName, "targetname" );
        if ( IsDefined( triggers ) && triggers.size > 0 )
        {
            break;
        }
        wait ( 1 );
    }

    if ( !IsDefined( triggers ) || triggers.size == 0 )
    {
        logprint( "[ZM-EE] " + level.script + ": no '" + targetName + "' entities found after polling (custom map?)\n" );
        return;
    }

    logprint( "[ZM-EE] Step watcher armed: " + stepKeyPrefix + " count=" + triggers.size + "\n" );

    for ( i = 0; i < triggers.size; i++ )
    {
        triggers[i] thread WatchT5SongTriggerStep( stepKeyPrefix, i + 1 );
    }
}

WatchT5SongTriggerStep( stepKeyPrefix, oneBasedIndex )
{
    self endon( "death" );
    level endon( "intermission" );

    stepKey = stepKeyPrefix + "_" + oneBasedIndex;

    self waittill( "trigger" );

    logprint( "[ZM-EE] Step fired: " + stepKey + "\n" );
    logprint( "GSE;ZW;easter_egg;step;" + stepKey + "\n" );
}

/////////////////////////////////////////////////////////
// Ascension (zombie_cosmodrome) — two parallel quests:
//
//   Song EE — three teddy bears (mus_teddybear). Stock spawns a runtime
//   trigger_radius beneath each bear (player must touch + use), so we
//   can't waittill("trigger") on the bear entity directly. Instead we
//   poll level.teddybear_counter — same pattern as T4 Der Riese flytrap.
//
//   Casimir Mechanism — six named flags, set as each step completes
//   (zombie_cosmodrome_eggs.gsc::init flag_inits all six). Step 6's flag
//   `weapons_combined` is also the canonical terminal for the main EE,
//   so we emit BOTH the step event and the canonical map-level event
//   from the same watcher (with the iw4m_ee_fired guard to prevent
//   re-emit, mirroring WaitForEasterEggComplete's contract).
//
// Step 3 (`switches_synced`) is hard-gated to 4 players in stock script
// (`pressed == 4`), so the quest can't physically complete sub-4P. Premium
// config sets MinPlayers=4 on the casimir quest to hide it from leaderboard
// renders for sub-4P matches; step events still flow regardless.
/////////////////////////////////////////////////////////
HookAscension()
{
    level endon( "intermission" );

    thread HookAscensionTeddyBears();
    thread HookAscensionCasimir();
}

HookAscensionTeddyBears()
{
    level endon( "intermission" );

    logprint( "[ZM-EE] Step watcher armed: t5_as_bear (polling level.teddybear_counter)\n" );

    // Same loop shape as T4 Der Riese flytrap_counter. Engine is single-
    // threaded so a ticked-past value would be missed if we slept too long;
    // 0.5s easily covers human reaction time between bear interactions.
    prev = 0;
    while ( !IsDefined( level.teddybear_counter ) || level.teddybear_counter < 3 )
    {
        if ( IsDefined( level.teddybear_counter ) && level.teddybear_counter > prev )
        {
            for ( i = prev + 1; i <= level.teddybear_counter && i <= 3; i++ )
            {
                stepKey = "t5_as_bear_" + i;
                logprint( "[ZM-EE] Step fired: " + stepKey + "\n" );
                logprint( "GSE;ZW;easter_egg;step;" + stepKey + "\n" );
            }
            prev = level.teddybear_counter;
        }
        wait ( 0.5 );
    }

    // 2→3 tick exits the loop early — flush any unobserved steps.
    for ( i = prev + 1; i <= 3; i++ )
    {
        stepKey = "t5_as_bear_" + i;
        logprint( "[ZM-EE] Step fired: " + stepKey + "\n" );
        logprint( "GSE;ZW;easter_egg;step;" + stepKey + "\n" );
    }
}

HookAscensionCasimir()
{
    level endon( "intermission" );

    logprint( "[ZM-EE] Step watcher armed: t5_as_cm (6 Casimir flags)\n" );

    // Order matches stock zombie_cosmodrome_eggs.gsc::init flag_init order
    // and the community walkthrough sequence (1=teleport, 2=power, 3=switches,
    // 4=plate, 5=lander, 6=weapons). Stock physically gates step 3 to 4P; the
    // others can be solo'd in script terms but the quest can't complete without
    // step 3. Premium UI hides this quest entirely for sub-4P matches.
    thread WatchT5Flag( "target_teleported",  "t5_as_cm_1", false );
    thread WatchT5Flag( "rerouted_power",     "t5_as_cm_2", false );
    thread WatchT5Flag( "switches_synced",    "t5_as_cm_3", false );
    thread WatchT5Flag( "pressure_sustained", "t5_as_cm_4", false );
    thread WatchT5Flag( "passkey_confirmed",  "t5_as_cm_5", false );
    thread WatchT5Flag( "weapons_combined",   "t5_as_cm_6", true  );  // canonical terminal
}

WatchT5Flag( flagName, stepKey, isCanonical )
{
    level endon( "intermission" );

    // Stock flag_init runs in zombie_cosmodrome_eggs::init, but we may race
    // it depending on script load order. Poll until level.flag[<name>] exists
    // before calling flag_wait, which would otherwise deref undefined and
    // throw a runtime cast error (same gotcha as T4 Der Riese hide_and_seek).
    while ( !IsDefined( level.flag ) || !IsDefined( level.flag[ flagName ] ) )
    {
        wait ( 0.5 );
    }

    flag_wait( flagName );

    logprint( "[ZM-EE] Step fired: " + stepKey + "\n" );
    logprint( "GSE;ZW;easter_egg;step;" + stepKey + "\n" );

    if ( !isCanonical )
    {
        return;
    }

    // Canonical terminal — also emit the map-level EE-complete event.
    if ( IsDefined( level.iw4m_ee_fired ) && level.iw4m_ee_fired )
    {
        logprint( "[ZM-EE] Suppressed re-emit on map=" + level.script + " (already fired)\n" );
        return;
    }
    level.iw4m_ee_fired = true;

    roundStr = "?";
    if ( IsDefined( level.round_number ) ) { roundStr = "" + level.round_number; }
    logprint( "[ZM-EE] EE complete fired for map=" + level.script + " round=" + roundStr + "\n" );
    logprint( "GSE;ZW;easter_egg;complete;" + level.script + "\n" );
}

/////////////////////////////////////////////////////////
// Call of the Dead (zombie_coast) — two parallel quests:
//
//   Song EE — three Element 115 fragments. Stock zombie_coast_amb.gsc
//   spawns runtime trigger_radius beneath each `mus_easteregg` STRUCT
//   (note: structs, not entities — getstructarray) and increments
//   level.meteor_counter on each touch+use. Same poll pattern as
//   Ascension teddy bears; can't waittill on a struct.
//
//   Ensemble Cast — 9 named flag steps, terminal `dmf` flag set
//   immediately before the existing `coast_easter_egg_achieved` notify.
//   We DO NOT mark dmf as canonical here because WaitForEasterEggComplete
//   already handles the notify — emitting the canonical from both paths
//   would double-fire. Premium config sets MinPlayers=2 on the Ensemble
//   Cast quest because:
//     • Step 3 (vodka, flag `bd`) PHYSICALLY can't fire solo — virgo
//       thread isn't spawned for `players.size <= 1` and there's no
//       side-effect path.
//     • Steps 4 (morse `aca`), 6 (foghorns `bp`), 7 (dials `ss`) DO
//       fire automatically in solo via stock script side-effects (door-
//       knock condition / metal_horse solo branch), so a solo run can
//       complete the EE — but the resulting "all coop steps done"
//       progression would advertise actions the player never performed.
//   Hide entirely on solo runs, render normally on 2P+.
/////////////////////////////////////////////////////////
HookCallOfDead()
{
    level endon( "intermission" );

    thread WatchT5MeteorCounterSong( "t5_cd_fragment" );
    thread HookCallOfDeadEnsemble();
}

HookCallOfDeadEnsemble()
{
    level endon( "intermission" );

    logprint( "[ZM-EE] Step watcher armed: t5_cd_ec (9 Ensemble Cast flags)\n" );

    // Order matches community walkthrough. Each maps to a flag set in
    // zombie_coast_eggs.gsc when that step's terminal action completes.
    // None are marked canonical — the canonical map-level event is fired
    // from WaitForEasterEggComplete on the existing `coast_easter_egg_achieved`
    // notify, which immediately follows `dmf` flag-set in stock script.
    thread WatchT5Flag( "ffd", "t5_cd_ec_1", false );  // step 2 — Fuse delivered
    thread WatchT5Flag( "hgd", "t5_cd_ec_2", false );  // step 3 — Generators destroyed (4)
    thread WatchT5Flag( "bd",  "t5_cd_ec_3", false );  // step 4 — Vodka delivered (coop-only, never solo)
    thread WatchT5Flag( "aca", "t5_cd_ec_4", false );  // step 5 — Morse code (auto-set in solo)
    thread WatchT5Flag( "shs", "t5_cd_ec_5", false );  // step 6 — Ship's bridge (wheel + levers)
    thread WatchT5Flag( "bp",  "t5_cd_ec_6", false );  // step 7 — Foghorns (auto-set in solo)
    thread WatchT5Flag( "ss",  "t5_cd_ec_7", false );  // step 8 — Tower dials (auto-set in solo)
    thread WatchT5Flag( "re",  "t5_cd_ec_8", false );  // step 9 — Sacrifice / Vrill device retrieved
    thread WatchT5Flag( "dmf", "t5_cd_ec_9", false );  // step 10 — Final knife / death-machine fire
}

/////////////////////////////////////////////////////////
// Shared helpers used by multiple T5 maps.
/////////////////////////////////////////////////////////

// Shared `level.meteor_counter` poll-to-3 song-EE watcher. Used by maps that
// follow the stock Treyarch pattern: 3 `mus_easteregg` STRUCTS, each spawning
// a runtime trigger_radius (so we can't waittill on the struct), with the
// counter incremented on each touch+use. Pattern: Coast (zombie_coast),
// Shangri-La (zombie_temple). Ascension uses level.teddybear_counter instead
// (different name) so it has its own watcher.
WatchT5MeteorCounterSong( stepKeyPrefix )
{
    level endon( "intermission" );

    logprint( "[ZM-EE] Step watcher armed: " + stepKeyPrefix + " (polling level.meteor_counter)\n" );

    // Same loop shape as HookAscensionTeddyBears / T4 Der Riese flytrap.
    // 0.5s cadence covers human reaction time between fragment interactions.
    prev = 0;
    while ( !IsDefined( level.meteor_counter ) || level.meteor_counter < 3 )
    {
        if ( IsDefined( level.meteor_counter ) && level.meteor_counter > prev )
        {
            for ( i = prev + 1; i <= level.meteor_counter && i <= 3; i++ )
            {
                stepKey = stepKeyPrefix + "_" + i;
                logprint( "[ZM-EE] Step fired: " + stepKey + "\n" );
                logprint( "GSE;ZW;easter_egg;step;" + stepKey + "\n" );
            }
            prev = level.meteor_counter;
        }
        wait ( 0.5 );
    }

    // 2→3 tick exits early — flush remainder.
    for ( i = prev + 1; i <= 3; i++ )
    {
        stepKey = stepKeyPrefix + "_" + i;
        logprint( "[ZM-EE] Step fired: " + stepKey + "\n" );
        logprint( "GSE;ZW;easter_egg;step;" + stepKey + "\n" );
    }
}

// Generic level-notify watcher. Used for stock notify-driven step events
// (e.g. _zombiemode_sidequests::stage_completed_internal which fires
// `<sq>_<stage>_completed`). isCanonical mirrors WatchT5Flag's contract.
WatchT5LevelNotify( notifyName, stepKey, isCanonical )
{
    level endon( "intermission" );

    level waittill( notifyName );

    logprint( "[ZM-EE] Step fired: " + stepKey + "\n" );
    logprint( "GSE;ZW;easter_egg;step;" + stepKey + "\n" );

    if ( !isCanonical )
    {
        return;
    }

    if ( IsDefined( level.iw4m_ee_fired ) && level.iw4m_ee_fired )
    {
        logprint( "[ZM-EE] Suppressed re-emit on map=" + level.script + " (already fired)\n" );
        return;
    }
    level.iw4m_ee_fired = true;

    roundStr = "?";
    if ( IsDefined( level.round_number ) ) { roundStr = "" + level.round_number; }
    logprint( "[ZM-EE] EE complete fired for map=" + level.script + " round=" + roundStr + "\n" );
    logprint( "GSE;ZW;easter_egg;complete;" + level.script + "\n" );
}

/////////////////////////////////////////////////////////
// Shangri-La (zombie_temple) — two parallel quests:
//
//   Song EE — three Element 115 fragments, same poll-counter pattern as
//   Coast (level.meteor_counter). Uses shared WatchT5MeteorCounterSong.
//
//   Time Travel Will Tell — uses the stock _zombiemode_sidequests
//   framework: 8 declared stages each emitting `sq_<name>_completed`
//   level notify on completion, plus 2 inter-stage flags
//   (gongs_resonating, meteorite_shrunk) that gate stage transitions.
//   The terminal stage (BaG) completion triggers the existing
//   `temple_sidequest_achieved` notify (already wired in
//   WaitForEasterEggComplete), so none of our watchers mark canonical
//   here — emitting from both paths would double-fire.
//
// Premium config sets MinPlayers=4 because step 2 (OaFC, floor tiles) has
// its solo auto-pass branch wrapped in /# #/ debug blocks (stripped in
// Pluto T5 production builds), and step 3 (DgCWf, water slide) requires
// `level._on_plate >= 3` simultaneously with someone going down — physically
// impossible with <4 players. Steps still fire regardless; UI hides quest
// for sub-4P matches.
/////////////////////////////////////////////////////////
HookShangriLa()
{
    level endon( "intermission" );

    thread WatchT5MeteorCounterSong( "t5_sl_fragment" );
    thread HookShangriLaSidequest();
}

HookShangriLaSidequest()
{
    level endon( "intermission" );

    logprint( "[ZM-EE] Step watcher armed: t5_sl_sq (10 Time Travel Will Tell steps)\n" );

    // Stages 2-8 use the sidequest framework's <sq>_<stagename>_completed
    // notify. Stage names are the case-sensitive identifiers from
    // declare_sidequest_stage() in zombie_temple_sq_*.gsc.
    thread WatchT5LevelNotify( "sq_OaFC_completed",  "t5_sl_sq_1", false );  // step 2 — Floor Tiles
    thread WatchT5LevelNotify( "sq_DgCWf_completed", "t5_sl_sq_2", false );  // step 3 — Water Slide
    thread WatchT5LevelNotify( "sq_LGS_completed",   "t5_sl_sq_3", false );  // step 4 — Water Slide Crystal
    thread WatchT5LevelNotify( "sq_PtT_completed",   "t5_sl_sq_4", false );  // step 5 — Gas Pipes
    thread WatchT5LevelNotify( "sq_StD_completed",   "t5_sl_sq_5", false );  // step 6 — Spikemores
    thread WatchT5LevelNotify( "sq_bttp_completed",  "t5_sl_sq_6", false );  // step 7 — Wall Panels + Snare
    thread WatchT5LevelNotify( "sq_bttp2_completed", "t5_sl_sq_7", false );  // step 8 — Mud Room Dials

    // Step 9 (gongs + dynamite catch) terminates with the gongs_resonating
    // flag set, NOT a sidequest stage — gongs are handled by gong_watcher
    // outside the framework. Step 10 (Fractilizer + crystal bounce) sets
    // meteorite_shrunk flag.
    thread WatchT5Flag( "gongs_resonating", "t5_sl_sq_8", false );  // step 9 — Gongs + dynamite catch
    thread WatchT5Flag( "meteorite_shrunk", "t5_sl_sq_9", false );  // step 10 — Meteorite shrink (Fractilizer)

    // Step 11 — final altar / reward. BaG stage completion is what triggers
    // the existing temple_sidequest_achieved notify, so canonical fire is
    // handled by WaitForEasterEggComplete.
    thread WatchT5LevelNotify( "sq_BaG_completed",   "t5_sl_sq_10", false );  // step 11 — Final reward
}

/////////////////////////////////////////////////////////
// Moon (zombie_moon) — two parallel quests:
//
//   Song EE — three Element 115 fragments (community-known as bears for
//   "Coming Home"). Same poll-counter pattern as Coast / Shangri-La.
//   Reuses shared WatchT5MeteorCounterSong helper.
//
//   Richtofen's Grand Scheme — uses the stock _zombiemode_sidequests
//   framework: 8 stage-completion notifies across 3 sidequests:
//     - `sq` main quest    (ss1, osc, sc, sc2, ss2)
//     - `be` sub-sidequest (Bouncing Egg — Vril Sphere & Big Bang)
//     - `ctvg` sub-quest   (Charge The Vril Generator — supercharged step)
//   The `tanks` sub-sidequest (Charge The Tanks) is a script-level
//   prereq for ctvg but isn't surfaced as a discrete community step.
//
//   Canonical terminal is the existing `moon_sidequest_big_bang_achieved`
//   notify in WaitForEasterEggComplete (fired from sq.gsc::do_launch
//   after be_stage_two_completed). All step watchers here are
//   isCanonical: false — emitting from both paths would double-fire.
//
// Premium config sets MinPlayers=4 because the script hard-walls steps
// 6+ (per community walkthrough: "Any step after this will require
// 4 players to complete"). Step events still fire regardless; UI hides
// quest for sub-4P matches.
/////////////////////////////////////////////////////////
HookMoon()
{
    level endon( "intermission" );

    thread WatchT5MeteorCounterSong( "t5_mn_fragment" );
    thread HookMoonRichtofen();
}

HookMoonRichtofen()
{
    level endon( "intermission" );

    logprint( "[ZM-EE] Step watcher armed: t5_mn_rgs (8 Richtofen's Grand Scheme stages)\n" );

    // Stage notifies follow the framework convention `<sidequest>_<stage>_completed`.
    thread WatchT5LevelNotify( "sq_ss1_completed",         "t5_mn_rgs_1", false );  // step 2 — Samantha Says (1st)
    thread WatchT5LevelNotify( "sq_osc_completed",         "t5_mn_rgs_2", false );  // step 3 — Lab Hacking (Open Source Code)
    thread WatchT5LevelNotify( "be_stage_one_completed",   "t5_mn_rgs_3", false );  // step 4 — Vril Sphere (Bouncing Egg 1)
    thread WatchT5LevelNotify( "sq_sc_completed",          "t5_mn_rgs_4", false );  // step 5 — Cryogenic Slumber Party (Soul Catch)
    thread WatchT5LevelNotify( "ctvg_charge_completed",    "t5_mn_rgs_5", false );  // step 6 — Supercharged Vril Device
    thread WatchT5LevelNotify( "sq_sc2_completed",         "t5_mn_rgs_6", false );  // step 7 — Richtofen's Betrayal (Soul Swap)
    thread WatchT5LevelNotify( "sq_ss2_completed",         "t5_mn_rgs_7", false );  // step 8 — Samantha Says (2nd)
    thread WatchT5LevelNotify( "be_stage_two_completed",   "t5_mn_rgs_8", false );  // step 9 — Big Bang Theory
}

/////////////////////////////////////////////////////////
// PWR — Map power state monitoring
/////////////////////////////////////////////////////////
//
// All T5 zombie maps set the unified "power_on" flag from _zombiemode.gsc
// after their per-map switch handler runs. Watching the flag is sufficient
// to detect activation across the entire game.
//
// Player attribution is best-effort: a parallel thread watches common
// use-trigger entity names ("use_power_switch", etc.) and records the
// activator's identity on level._iw4m_power_activator with a timestamp.
// When the flag fires, we check if a recent (<5s) activation was recorded
// and emit player-attributed if so, world-attributed otherwise.
//
// T5 has no power_off mechanic in stock maps — flag is never cleared.
// The state-change loop still polls for flag clear in case custom maps
// implement it (and so the same code drops cleanly into T6 TranZit).
/////////////////////////////////////////////////////////

WatchPowerSwitches()
{
    level endon( "intermission" );

    // Wait briefly for map entities to be available.
    wait ( 2 );

    candidates = [];
    // Stock names: most maps, Der Riese, Verruckt, Shangri-La (two water valves).
    candidates[0] = "use_elec_switch";
    candidates[1] = "use_power_switch";
    candidates[2] = "use_master_switch";
    candidates[3] = "power_trigger_left";
    candidates[4] = "power_trigger_right";
    candidates[5] = "power_switch_trig";
    candidates[6] = "power_button";

    triggers = [];
    for ( c = 0; c < candidates.size; c++ )
    {
        ents = getentarray( candidates[c], "targetname" );
        for ( i = 0; i < ents.size; i++ )
        {
            triggers[triggers.size] = ents[i];
        }
    }

    for ( t = 0; t < triggers.size; t++ )
    {
        triggers[t] thread WatchSinglePowerSwitch();
    }
}

WatchSinglePowerSwitch()
{
    level endon( "intermission" );

    for ( ;; )
    {
        self waittill( "trigger", who );
        if ( IsPlayer( who ) )
        {
            level._iw4m_power_activator = who;
            level._iw4m_power_activator_time = gettime();
        }
    }
}

WatchPowerStateChanges()
{
    level endon( "intermission" );

    while ( true )
    {
        flag_wait( "power_on" );
        // Several maps set the flag in the same frame as the press; let WatchSinglePowerSwitch
        // record who pressed first.
        wait ( 0.05 );
        EmitPowerOn();

        // Spin while flag remains set. T5 stock maps never clear it
        // (loop exits only on end_game endon). T6 TranZit clears it
        // on bus power loss / pylon disconnect — same code reused there.
        while ( flag( "power_on" ) )
        {
            wait ( 0.5 );
        }
        EmitPowerOff();
    }
}

EmitPowerOn()
{
    activator = undefined;
    if ( IsDefined( level._iw4m_power_activator ) && IsDefined( level._iw4m_power_activator_time ) )
    {
        // Some maps set the flag a while after the press (lever animations, Shangri-La's
        // water wheels). Later than this it was not the switch: fall through to world.
        if ( gettime() - level._iw4m_power_activator_time < 30000 )
        {
            activator = level._iw4m_power_activator;
        }
    }

    if ( IsDefined( activator ) )
    {
        logPrint( "GSE;ZW;power;on;player;" + BuildPlayerInfoString( activator ) + "\n" );
    }
    else
    {
        logPrint( "GSE;ZW;power;on;world\n" );
    }
}

EmitPowerOff()
{
    // Power-off is rare and not player-attributed in stock maps (TranZit
    // bus power loss is the only stock case). Always emit as world.
    logPrint( "GSE;ZW;power;off;world\n" );
}

// Periodic emission of (round, zombies-remaining-to-spawn, currently-alive). Lets
// the live modal compute true "zombies cleared" = budget - remaining - alive,
// which captures trap kills / environmental kills / friendly grenade splash —
// all things that don't credit to a player's kill count but still reduce the
// round's spawn pool. Without this, live SPH would systematically over-estimate
// pace on trap-heavy strategies.
//
// Throttle: every 5s, only emits when remaining or alive changed since last
// emission. Matches the live-modal poll cadence — no point emitting faster
// than the UI refreshes. ~12 lines/min on an active round, none during
// intermission.
WatchZombiesRemaining()
{
    level endon( "intermission" );
    last_remaining = -1;
    last_alive = -1;
    while ( true )
    {
        wait( 5 );
        if ( !IsDefined( level.zombie_total ) || !IsDefined( level.round_number ) )
        {
            continue;
        }
        remaining = level.zombie_total;
        alive = get_enemy_count();
        if ( remaining == last_remaining && alive == last_alive )
        {
            continue;
        }
        logPrint( "GSE;ZW;zombies;" + level.round_number + ";" + remaining + ";" + alive + "\n" );
        last_remaining = remaining;
        last_alive = alive;
    }
}
