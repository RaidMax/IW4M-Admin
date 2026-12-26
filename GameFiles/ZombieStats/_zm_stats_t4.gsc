#include maps\_utility; 
#include common_scripts\utility; 
#include maps\_zombiemode_utility; 

Init()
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
    // gettime() returns 0 at Init time on T4 (engine clock not yet running),
    // so we don't use it here. The lookup index is (ServerId, GameMatchId)
    // so cross-server collisions are harmless either way.
    // Set once per Init (= once per map load).
    setdvar( "sv_iw4m_zm_matchid", "" + randomint( 1000000 ) + "_" + randomint( 1000000 ) );

    thread WaitForRoundChange();
    thread WaitForPlayerConnect();
    thread WaitForPowerupSpawned();
    thread WaitForWeaponPurchases();
    thread WaitForPackAPunch();
    thread WaitForDoorPurchases();
    thread WaitForMysteryBox();
    thread WaitForTrapActivations();
    thread WaitForEasterEggComplete();
    thread WaitForEasterEggSteps();
    thread WatchPowerSwitches();
    thread WatchPowerStateChanges();
    thread WatchZombiesRemaining();
    thread WatchMixedRounds();

    // --- Zombie Event Log Format --- //
    // Combat events (legacy format):
    //   AK, AD, K, D = kills/damage (unchanged)
    //   RD, RC = round data/complete (unchanged)
    //
    // Unified ZP/ZW format:
    //   ZP;{player};down                                    = player downed
    //   ZP;{player};revive;{reviver}                        = player co-op revived
    //   ZP;{player};revive;self                             = self-revive (T5+; T4 never emits — no self-revive mechanic in W@W)
    //   ZP;{player};perk;buy;{perkName};{cost}              = perk purchased (weapon-switch poll — T4 has no perk_bought notify)
    //   ZP;{player};powerup;grab;{powerupName}              = powerup grabbed
    //   ZP;{player};weapon;buy;{weaponName};{cost}          = wall weapon purchase
    //   ZP;{player};weapon;upgrade;{old};{new};{cost}       = pack-a-punch
    //   ZP;{player};weapon;abandon;{weapon};{cost}          = pap timeout
    //   ZP;{player};box;take;{weaponName};{cost}            = box weapon taken
    //   ZP;{player};box;pass;{weaponName};{cost}            = box weapon passed
    //   ZP;{player};box;teddy;{cost}                        = teddy bear (box moves)
    //   ZP;{player};door;buy;{cost}                         = door/debris opened
    //   ZP;{player};trap;activate;{trapType};{cost}         = trap activated
    //   ZW;round_special;{round};{type}                     = dog round (T4 only has dog_round flag)
    //   ZW;zombies;{round};{remaining};{alive}              = engine zombies-left poll
    //   ZW;power;on;world|player;[info]                     = power activated (T4 never powers off)
    //   ZW;easter_egg;step;{key}                            = EE progress
    //   ZW;easter_egg;complete;{map}                        = EE finalised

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

    // Powerups are observed via proximity polling in WaitForPowerupSpawned
    // / WaitForPowerupGrab, NOT by hooking level.zombie_powerup_grab_func.
    // Hooking that callback replaces the engine's own grab function, which
    // stops the powerup effect from being applied (Max Ammo wouldn't refill,
    // Insta-Kill wouldn't trigger, etc.).
}

/////////////////////////////////////////////////////////
// Re-installs our combat-event hooks if a map script
// overwrites them post-init. Stock T4 maps don't do this,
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

        // the PlayerRevived callback is not setup to allow overriding
        // so we need to wait for the hard-coded player notify
        player thread WaitForPlayerRevive();

        // verruckt does not track the perks as stats like der reise and shi no,
        // so we wait for the weapon to switch to perk weapon bottle
        player thread WaitForPlayerWeaponSwitch();

        // zm mode does not actually kill a player after down timer expires
        // they get put into spectator without a kill callback
        player thread WaitForPlayerZombified();
        player thread TrackPlayerDowned();
        player thread TrackPlayerSpawned();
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

        LogPrint( "GSE;K;" + BuildPlayerInfoString( self ) + ";-1;-1;axis;Zombie;default_weapon;0;MOD_MELEE;none\n" );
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
        self waittill( "player_revived", reviver );
        self.iw4m_downed = false;

        // give time for the weapon switch to occur
        wait ( 0.1 ); 

        if ( !IsDefined( reviver ) || !IsPlayer( reviver ) )
        {
            players = get_players();

            // reviver only passed on der riese, so we have check if anyone
            // has used the revive weapon recently instead
            for ( i = 0; i < players.size; i++ )
            {
                didPerformRevive = IsPlayer( players[i] ) && 
                    IsDefined( players[i].lastUsedSyrette ) && 
                    gettime() - players[i].lastUsedSyrette <= 250;

                if ( didPerformRevive )
                {
                    reviver = players[i];
                    players[i].lastUsedSyrette = 0;
                    break;
                }
            }
        }

        LogPrint( "GSE;ZP;" + BuildPlayerInfoString( self ) + ";revive;" + BuildPlayerInfoString( reviver ) + "\n" );
    }
}

/////////////////////////////////////////////////////////
// Waits until player changes weapons and checks to see
// if weapon is a perk weapon. Prints to gamelog if true.
//
// Engine limitation: T4 has NO perk_bought notify and NO
// level.perk_bought_func hookpoint. vending_trigger_think
// in _zombiemode_perks.gsc grants the perk via SetPerk()
// + increments player.stats["perks"], but never emits any
// player notify we could subscribe to. Weapon-switch poll
// is therefore the only detection path on T4. Edge case:
// if a player buys a perk and is downed/killed before the
// next 0.1s tick, the perk-bought emission is dropped.
// T5/T6/T7 all moved to notify-driven detection.
/////////////////////////////////////////////////////////
WaitForPlayerWeaponSwitch()
{
    self endon( "disconnect" );

    self waittill( "spawned_player" );
    currentWeapon = self getCurrentWeapon();

    ///#
    // todo: remove
    //self.score = 1000000;
    //#/

    for ( ;; )
    {
        wait ( 0.1 );

        if ( !IsAlive ( self ) )
        {
            continue;
        }

        newWeapon = self getCurrentWeapon();

        if ( currentWeapon != newWeapon )
        {
            if ( currentWeapon == "syrette" )
            {
                self.lastUsedSyrette = gettime();
            }

            currentWeapon = newWeapon;

            if ( IsSubStr( currentWeapon, "zombie_perk" ) )
            {
                LogPrint( "GSE;ZP;" + BuildPlayerInfoString( self ) + ";perk;buy;" + currentWeapon + ";0\n" );
            }
        }
    }
}

/////////////////////////////////////////////////////////
// Periodically checks active script_models to see if any
// have a defined powerup_name. If so monitors for pickup
/////////////////////////////////////////////////////////
WaitForPowerupSpawned()
{
    lastDropCount = -1;
    ticks = 0;

    for ( ;; )
    {
        // The power-up entity is unnamed and nothing announces it, but the game counts its drops.
        // Listing every model on the map is costly, so only do that when the count moves. Drops it
        // doesn't count (the Der Riese teleporter) are picked up by a scan every half second.
        // Overriding level.zombie_powerup_grab_func would stop the power-up's effect.
        dropCount = 0;

        if ( IsDefined( level.powerup_drop_count ) )
        {
            dropCount = level.powerup_drop_count;
        }

        if ( dropCount != lastDropCount || ticks >= 10 )
        {
            lastDropCount = dropCount;
            ticks = 0;
            models = GetEntArray( "script_model", "classname" );

            for ( i = 0; i < models.size; i++ )
            {
                if ( IsDefined( models[i].powerup_name ) && !IsDefined( models[i].isWaiting ) )
                {
                    models[i] thread WaitForPowerupGrab();
                }
            }
        }

        ticks++;
        wait ( 0.05 );
    }
}

/////////////////////////////////////////////////////////
// Waits until a player gets within proximity of a powerup
// or the powerup despawns. Write powerup to game log
/////////////////////////////////////////////////////////
WaitForPowerupGrab()
{
    self.isWaiting = true;

    self endon( "powerup_timedout" );
    self endon( "powerup_grabbed" );

    while ( IsDefined( self ) )
    {
        players = Get_Players();

        for ( i = 0; i < players.size; i++ )
        {
            // this is not ideal, but this is the only way 
            // to properly replicate how the powerup grab 
            // is determined in the original code
            if ( Distance( players[i].origin, self.origin ) < 64 )
            {
                powerup = "unknown";

                if ( IsDefined( self.powerup_name ) )
                {
                    powerup = self.powerup_name;
                }

                self.isWaiting = false;

                LogPrint( "GSE;ZP;" + BuildPlayerInfoString( players[i] ) + ";powerup;grab;" + powerup + "\n" );

                return;
            }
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
        PrintLn( "WaitForRoundStart TRIGGERED" );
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
            LogPrint( "GSE;K;" + playerInfo + ";-1;-1;axis;Zombie;default_weapon;0;MOD_MELEE;none\n");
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
        // static budget formula doesn't apply (dogs replace the regular
        // zombie spawn budget; SPH would render visibly wrong otherwise).
        // T4 only has dog rounds (Shi No Numa / Der Riese hellhounds);
        // flag_exists guards keep us safe on maps that never initialised
        // the flag (e.g. Nacht der Untoten, Verruckt).
        EmitSpecialRoundIfAny();
    }
}

EmitSpecialRoundIfAny()
{
    // T4 doesn't expose flag_exists() — guard with IsDefined on the underlying
    // level.flag dict entry (portable across T4/T5/T6 and avoids T4's flag()
    // assertEx on uninitialised flag names).
    specialType = "";
    if ( IsDefined( level.flag ) && IsDefined( level.flag[ "dog_round" ] ) && level.flag[ "dog_round" ] )
    {
        specialType = "dog";
    }

    if ( specialType != "" )
    {
        logPrint( "GSE;ZW;round_special;" + level.round_number + ";" + specialType + "\n" );
    }
}

//-------------------//
//---- Callbacks ----//
//-------------------//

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

OnActorDamage( eInflictor, eAttacker, iDamage, iDFlags, sMeansOfDeath, sWeapon, vPoint, vDir, sHitLoc, iModelIndex, iTimeOffset )
{
    // Pre-hit health; read back by OnActorKilled to cap the final blow.
    self.iw4m_health = self.health;

    if ( IsPlayer( eInflictor ) || IsPlayer( eAttacker ) || IsPlayer( self ) )
    {
        victimInfo = BuildPlayerInfoString( self );
        attackerInfo = BuildPlayerInfoString( eAttacker );

        if ( IsPlayer( eInflictor ) )
        {
            attackerInfo = BuildPlayerInfoString( eInflictor );
        }

        // we only want to log damage if they aren't going to die
        if ( IsDefined( self.health ) && iDamage < self.health )
        {
            reportedDamage = iDamage;
            cap = self GetReportedDamageCap();
            if ( IsDefined( cap ) && reportedDamage > cap )
            {
                reportedDamage = cap;
            }

            LogPrint( "GSE;AD;" + victimInfo +  ";" + attackerInfo + ";" + sWeapon + ";" + reportedDamage + ";" + sMeansOfDeath + ";" + sHitLoc + "\n" );
        }
    }

    [[level.callbackActorDamageOriginal]]( eInflictor, eAttacker, iDamage, iDFlags, sMeansOfDeath, sWeapon, vPoint, vDir, sHitLoc, iModelIndex, iTimeOffset );
}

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

        LogPrint( "GSE;AK;" + victimInfo + ";" + attackerInfo + ";" + sWeapon + ";" + damage + ";" + sMeansOfDeath + ";" + sHitLoc + "\n" );
    }

    [[level.callbackActorKilledOriginal]]( eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, iTimeOffset );
}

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

        LogPrint( "GSE;D;" + BuildPlayerInfoString( self ) + ";" + attackerInfo + ";" + sWeapon + ";" + damage + ";" + sMeansOfDeath + ";" + sHitLoc + "\n" );
    }
}

OnPlayerDowned( eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, psOffsetTime, deathAnimDuration )
{
    // sometimes this callback can be executed multiple times while the player is still downed
    // this struct is set to undefined when they die or get revived
    if ( IsDefined( self.revivetrigger ) )
    {    
        return;
    }

    self.iw4m_downed = true;
    LogPrint( "GSE;ZP;" + BuildPlayerInfoString( self ) + ";down\n" );

    [[level.callbackPlayerLastStandOriginal]]( eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, psOffsetTime, deathAnimDuration );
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

        LogPrint( "GSE;RD;" + BuildPlayerInfoString( players[i] ) + ";" + totalScore + ";" + currentScore + ";" + currentRound + ";" + isGameOver + "\n" );
    }

    // Ensure all RD events are processed before RC triggers StartNextRound
    // which clears round states. Without this wait, RC can race ahead of
    // late-arriving RD events due to IW4MAdmin's concurrent event processing.
    wait ( 0.1 );

    setdvar( "sv_iw4m_zm_round", currentRound );
    LogPrint( "GSE;RC;" + currentRound + "\n" );
}

/////////////////////////////////////////////////////////
// Economy event hooks — wall buys, box, doors, traps
// T4 uses entity-based trigger listeners.
// No buildables in T4. Traps are per-map (electric only).
/////////////////////////////////////////////////////////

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

// Mirrors the engine's has_weapon_or_upgrade (Der Riese _zombiemode_weapons.gsc): the
// upgraded variant is only queried when the map registered it.
PlayerHasWeaponOrUpgrade( player, weaponName )
{
    if ( player HasWeapon( weaponName ) )
    {
        return true;
    }

    upgradedName = weaponName + "_upgraded";
    return IsDefined( level.zombie_include_weapons ) && IsDefined( level.zombie_include_weapons[upgradedName] ) && player HasWeapon( upgradedName );
}

WeaponListHasWeaponOrUpgrade( weapons, weaponName )
{
    if ( !IsDefined( weapons ) )
    {
        return false;
    }

    for ( i = 0; i < weapons.size; i++ )
    {
        if ( weapons[i] == weaponName || weapons[i] == weaponName + "_upgraded" )
        {
            return true;
        }
    }

    return false;
}

// Wall buy triggers use targetname "weapon_upgrade" and have a
// .zombie_weapon_upgrade property with the weapon name. Cost is in
// level.zombie_weapons[weaponName].cost (NOT on the trigger entity —
// trigger.zombie_cost is only used for cabinet first-purchase pricing).
//
// Note: Pack-a-Punch is handled separately by WaitForPackAPunch.
// PaP uses "zombie_vending_upgrade" triggers — a completely different
// entity type. Earlier versions tried to detect PaP here via
// IsSubStr("_upgraded") but wall buy triggers never have upgraded
// weapon names on them.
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

        cost = 0;
        if ( IsDefined( level.zombie_weapons ) && IsDefined( level.zombie_weapons[weaponName] ) && IsDefined( level.zombie_weapons[weaponName].cost ) )
        {
            cost = level.zombie_weapons[weaponName].cost;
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

        LogPrint( "GSE;ZP;" + BuildPlayerInfoString( player ) + ";weapon;buy;" + weaponName + ";" + cost + "\n" );

        // Another press before the next snapshot must not count as a second purchase.
        player.iw4m_weapons_snapshot = player GetWeaponsList();
    }
}

/////////////////////////////////////////////////////////
// T4 Pack-a-Punch detection (Der Riese + Der-Riese-derived custom maps).
//
// Engine reference: `_zombiemode_perks.gsc::vending_upgrade()` per
// "zombie_vending_upgrade" trigger entity. Key state/notifies:
//   - self waittill("trigger", player)        — BUY press
//   - self.current_weapon = currentWeapon     — set after engine accepts buy
//                                                (gates: score>=5000, weapon
//                                                in level.zombie_include_weapons
//                                                with "_upgraded" variant,
//                                                !laststand, !throwing,
//                                                !switching)
//   - ~3.5s upgrade animation
//   - self notify("pap_taken")                — engine fires when buyer grabs
//   - self notify("pap_timeout")              — engine fires after ~15s no grab
//   - self.current_weapon = ""                — iter ends
//
// Detection mirrors the box-detection design:
//   - WatchPapTakenFlag / WatchPapTimeoutFlag — bridge engine notifies to
//     per-iter flags for outcome resolution
//   - WatchPapTriggerForBuyer                  — lock-first buyer capture with
//     affordability + upgradeable gates client-side replicating engine's own
//     checks. VerifyPapBuyerLock unlocks 0.25s later if engine didn't accept
//     (handles the laststand/throwing/switching gates we don't replicate).
//   - WatchPapOutcome                          — iter loop. Phase 1 polls
//     current_weapon empty→non-empty (engine accepted a buy). Phase 2 polls
//     non-empty→empty (iter ended). Resolves outcome from flag state with
//     buyer-weapon match check, emits the appropriate event.
//
// Emits:
//   - weapon;upgrade;{old};{new};5000  — pap_taken (player took the upgrade)
//   - weapon;abandon;{weapon};5000     — pap_timeout (player walked away)
//
// Per-trigger state:
//   - self.iw4m_pap_taken_flag        — set by WatchPapTakenFlag, reset per iter
//   - self.iw4m_pap_timeout_flag      — set by WatchPapTimeoutFlag, reset per iter
//   - self.iw4m_pap_buyer             — locked by WatchPapTriggerForBuyer,
//                                        unlocked by VerifyPapBuyerLock if rejected,
//                                        reset per iter at Phase 1 entry
//   - self.iw4m_pap_buyer_weapon      — captured at lock time for the match check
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

// T4 engine does NOT emit pap_player_disconnected (T6/T7's _zm_perks.gsc does;
// T4's _zombiemode_perks.gsc has no equivalent). We synthesise it via the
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
        if ( !IsDefined( who.score ) || who.score < 5000 )
        {
            continue;
        }

        // T4 weapon naming: bare name with "_upgraded" variant in
        // level.zombie_include_weapons (no _zm suffix as in T5/T6).
        weapon = who GetCurrentWeapon();
        if ( weapon == "" || weapon == "none" )
        {
            continue;
        }
        if ( !IsDefined( level.zombie_include_weapons ) || !IsDefined( level.zombie_include_weapons[weapon] ) )
        {
            continue;
        }
        if ( !IsDefined( level.zombie_include_weapons[weapon + "_upgraded"] ) )
        {
            continue;
        }

        self.iw4m_pap_buyer = who;
        self.iw4m_pap_buyer_weapon = weapon;
        self thread WatchPapBuyerDisconnect();

        // Verify engine actually accepted within ~5 frames; unlock otherwise.
        // Handles engine-side gates we don't replicate (laststand, throwing
        // grenade, switching weapons).
        self thread VerifyPapBuyerLock();
    }
}

VerifyPapBuyerLock()
{
    // Poll for engine acceptance up to 2s. Single 0.25s wait was too short on
    // T6 (engine sometimes delays setting self.current_weapon past 0.25s,
    // unlocking legit buyer → later stale F-press re-locks wrong weapon →
    // false mismatch → skipped emit). Polling fix is identical across T4/T5/T6
    // even though only T6 was observed failing — defensive consistency.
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
            LogPrint( "GSE;ZP;" + BuildPlayerInfoString( self.iw4m_pap_buyer ) + ";weapon;upgrade;" + oldWeapon + ";" + newWeapon + ";5000\n" );
        }
        else if ( isTimeout )
        {
            LogPrint( "GSE;ZP;" + BuildPlayerInfoString( self.iw4m_pap_buyer ) + ";weapon;abandon;" + oldWeapon + ";5000\n" );
        }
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
}

// Door/debris triggers fire on every touch and every press, and the engine's door_think
// (blockers / blockers_new) wakes on the same "trigger" notify in no guaranteed order
// relative to this thread. So nothing is decided at wake time: after waittillframeend the
// engine has either charged the player or not, and a purchase is recognised by its
// persistent side effect (DoorPurchaseCommitted). The watcher keeps listening until a
// purchase is seen, and each door (shared target) is credited once.
WatchDoorPurchase()
{
    // Power-opened doors are never bought.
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

        LogPrint( "GSE;ZP;" + BuildPlayerInfoString( player ) + ";door;buy;" + cost + "\n" );
        return;
    }
}

// True when the engine charged for this door/debris during the frame that just ended.
DoorPurchaseCommitted( trig, doorParts, player, scoreAtWake, cost )
{
    // Debris and the classic (Nacht/Verruckt/Shi No Numa) rotate/move doors delete every
    // trigger of the blocker in the same frame as the charge.
    if ( !IsDefined( trig ) )
    {
        return true;
    }

    // Der Riese door_think marks each door part moving in the same frame as the charge.
    if ( IsDefined( doorParts ) && doorParts.size > 0 && IsDefined( doorParts[0] ) && IsDefined( doorParts[0].door_moving ) )
    {
        return true;
    }

    // No persistent marker (classic slide_apart doors): the charge is only visible when this
    // thread woke before the engine's, as a drop of the full cost within this frame.
    return IsDefined( player ) && IsDefined( scoreAtWake ) && IsDefined( player.score ) && player.score <= scoreAtWake - cost;
}

/////////////////////////////////////////////////////////
// T4 Mystery Box Detection (all stock T4 maps + Der-Riese-derived customs).
//
// Engine reference: `_zombiemode_weapons.gsc` per map (treasure_chest_think and
// treasure_chest_weapon_spawn). One pull is:
//   1. A press on the chest ("trigger" on the chest entity) that the engine accepts. It
//      charges the buyer, sets self.timedOut = false and disables the trigger.
//   2. weapon_spawn_org notify("randomization_done") when the animation ends, once per pull.
//      Entity chain: chest -> lid (self.target) -> weapon_spawn_org (lid.target).
//   3. The outcome:
//        teddy - level flag "moving_chest_now", set before randomization_done (Nacht has none)
//        take  - self notify("user_grabbed_weapon")
//        pass  - self.timedOut = true after 12s
//
// weapon_spawn_org.weapon_string holds the offered weapon. It is assigned once per pull and
// keeps its value until the next one, so it cannot be used to notice a pull: the same weapon
// twice in a row looks like nothing happened.
//
// Buyer: the engine tells nobody who paid (Der Riese's self.chest_user is only set after the
// animation and not at all on a teddy). Accepting a buy disables the trigger until the
// animation ends, so the last player to press before randomization_done is the buyer. Rejected
// presses (no money, reviving) come before it and are overwritten.
/////////////////////////////////////////////////////////
WaitForMysteryBox()
{
    wait ( 5 );

    chests = getEntArray( "treasure_chest_use", "targetname" );

    if ( !IsDefined( chests ) || chests.size == 0 )
    {
        return;
    }

    for ( i = 0; i < chests.size; i++ )
    {
        if ( !IsDefined( chests[i].target ) )
        {
            continue;
        }

        lid = getent( chests[i].target, "targetname" );
        if ( !IsDefined( lid ) || !IsDefined( lid.target ) )
        {
            continue;
        }

        weaponSpawnOrg = getent( lid.target, "targetname" );
        if ( !IsDefined( weaponSpawnOrg ) )
        {
            continue;
        }

        chests[i].iw4m_box_user_grabbed = false;

        chests[i] thread WatchBoxOutcome( weaponSpawnOrg );
        chests[i] thread WatchBoxLastPresser();
        chests[i] thread WatchUserGrabbedFlag();
    }
}

// Fires on all four stock maps right before the weapon is given.
WatchUserGrabbedFlag()
{
    for ( ;; )
    {
        self waittill( "user_grabbed_weapon" );
        self.iw4m_box_user_grabbed = true;
    }
}

WatchBoxLastPresser()
{
    for ( ;; )
    {
        self waittill( "trigger", who );

        // The engine also notifies this with `level` when the offer times out.
        if ( IsDefined( who ) && IsPlayer( who ) )
        {
            self.iw4m_box_last_presser = who;
        }
    }
}

WatchBoxOutcome( weaponSpawnOrg )
{
    for ( ;; )
    {
        weaponSpawnOrg waittill( "randomization_done" );

        buyer = self.iw4m_box_last_presser;
        self.iw4m_box_user_grabbed = false;
        isTeddy = IsDefined( level.flag ) && IsDefined( level.flag[ "moving_chest_now" ] ) && level.flag[ "moving_chest_now" ];

        // Nacht assigns weapon_string right after the notify, in the same frame.
        waittillframeend;

        weaponName = "undef";
        if ( IsDefined( weaponSpawnOrg.weapon_string ) )
        {
            weaponName = weaponSpawnOrg.weapon_string;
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

        // The offer lasts 12s; 25s means a custom chest whose outcome we cannot see.
        waited = 0;
        while ( !isTeddy && !self.iw4m_box_user_grabbed && !( IsDefined( self.timedOut ) && self.timedOut ) && waited < 25 )
        {
            wait ( 0.1 );
            waited = waited + 0.1;
        }

        if ( !IsDefined( buyer ) || !IsPlayer( buyer ) )
        {
            continue;
        }

        if ( isTeddy )
        {
            LogPrint( "GSE;ZP;" + BuildPlayerInfoString( buyer ) + ";box;teddy;" + cost + "\n" );
        }
        else if ( self.iw4m_box_user_grabbed )
        {
            LogPrint( "GSE;ZP;" + BuildPlayerInfoString( buyer ) + ";box;take;" + weaponName + ";" + cost + "\n" );
        }
        else if ( IsDefined( self.timedOut ) && self.timedOut )
        {
            LogPrint( "GSE;ZP;" + BuildPlayerInfoString( buyer ) + ";box;pass;" + weaponName + ";" + cost + "\n" );
        }
    }
}

/////////////////////////////////////////////////////////
// T4 traps are per-map with unique targetnames:
//   Der Riese: warehouse_electric_trap, wuen_electric_trap, bridge_electric_trap
//   Verrückt:  gas_access
//   Shi No Numa: elec_trap_trig, pendulum_buy_trigger
//
// Instead of listing every name, scan all trigger_use entities
// and match targetnames containing "trap" or known keywords.
// This catches custom map traps too (anything with "trap" in name).
/////////////////////////////////////////////////////////
WaitForTrapActivations()
{
    wait ( 2 );

    allTriggers = getEntArray( "trigger_use", "classname" );

    for ( i = 0; i < allTriggers.size; i++ )
    {
        if ( !IsDefined( allTriggers[i].targetname ) )
        {
            continue;
        }

        name = allTriggers[i].targetname;

        // Match any trigger with "trap" in the name (covers electric_trap, fan_trap, acid_trap, etc.)
        // Also match known non-standard names:
        //   Verrückt: gas_access (electric traps)
        //   Shi No Numa: pendulum_buy_trigger (flogger trap)
        if ( IsSubStr( name, "trap" ) || name == "gas_access" || name == "pendulum_buy_trigger" )
        {
            allTriggers[i] thread WatchTrapActivation();
        }
    }
}

WatchTrapActivation()
{
    cost = 1000;
    if ( IsDefined( self.zombie_cost ) )
    {
        cost = self.zombie_cost;
    }

    for ( ;; )
    {
        self waittill( "trigger", player );

        if ( !IsDefined( player ) || !IsPlayer( player ) )
        {
            continue;
        }

        // The engine only activates when the player can pay and the trap is idle, and its
        // handler may run before or after this thread on the same notify. Decide after the
        // frame: the trap's own in_use flag flips to 1 in the same frame as the charge.
        scoreAtWake = player.score;
        waittillframeend;

        if ( !IsDefined( self ) )
        {
            return;
        }

        if ( !IsDefined( player ) )
        {
            continue;
        }

        stateOwner = TrapStateOwner( self );

        if ( !IsDefined( stateOwner ) )
        {
            // Unknown (custom map) trap: no engine state to read, so only a charge of the full
            // cost observed within this frame counts as an activation.
            if ( !IsDefined( scoreAtWake ) || !IsDefined( player.score ) || player.score > scoreAtWake - cost )
            {
                continue;
            }
        }
        else
        {
            if ( !stateOwner.in_use )
            {
                continue;
            }

            // Presses during the cooldown see in_use == 1 too; credit each activation once.
            if ( IsDefined( stateOwner.iw4m_trap_credited ) )
            {
                continue;
            }

            stateOwner.iw4m_trap_credited = true;
            stateOwner thread ClearTrapCreditWhenIdle();
        }

        trapType = "electric";
        if ( IsDefined( self.targetname ) && self.targetname == "pendulum_buy_trigger" )
        {
            trapType = "pendulum";
        }

        // The pendulum gets its price only once its area is open.
        if ( IsDefined( self.zombie_cost ) )
        {
            cost = self.zombie_cost;
        }

        LogPrint( "GSE;ZP;" + BuildPlayerInfoString( player ) + ";trap;activate;" + trapType + ";" + cost + "\n" );
    }
}

// Entity holding the engine's activation flag: Der Riese electric traps keep it on the
// damage trigger (zombie_dmg_trig.in_use, nazi_zombie_factory.gsc); Verruckt gas_access and
// the Shi No Numa electric/pendulum traps keep it on the buy trigger itself (self.in_use).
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
    while ( IsDefined( self ) && IsDefined( self.in_use ) && self.in_use )
    {
        wait ( 0.1 );
    }

    if ( IsDefined( self ) )
    {
        self.iw4m_trap_credited = undefined;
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
// T4 has only one map with a tracked EE — Der Riese's "Fly Trap"
// (achievement DLC3_ZOMBIE_ANTI_GRAVITY at nazi_zombie_factory.gsc:1530).
// The engine fires achievement_notify directly with no `level notify`.
//
// Phases:
//   1. Player shoots fly trap control panel with an upgraded weapon
//      → flag_set("hide_and_seek")  [phase START — NOT completion]
//   2. Player must then shoot all 3 hidden targets
//      (ee_exp_monkey, ee_bowie_bear, ee_perk_bear). Each shot increments
//      level.flytrap_counter. When counter == 3, EE is complete.
//
// We poll level.flytrap_counter rather than flag_wait on the per-target
// flags because those flags are flag_init'd inside hide_and_seek_target()
// only after flytrap() runs — flag_wait on an uninitialized flag asserts.
// Polling an integer is safe regardless of init order.
//
// Other T4 maps (Nacht, Verruckt, Shi No Numa) have no main EE → no-op.
/////////////////////////////////////////////////////////
WaitForEasterEggComplete()
{
    level endon( "intermission" );

    if ( level.script != "nazi_zombie_factory" )
    {
        logprint( "[ZM-EE] No EE watcher configured for map=" + level.script + "\n" );
        return;
    }

    logprint( "[ZM-EE] Watcher armed: map=" + level.script + " counter=level.flytrap_counter target=3\n" );

    // Step 1: panel-shot phase-start. Stock script flag_set("hide_and_seek") right
    // after the panel is shot with an upgraded weapon. The watcher polls IsDefined
    // before calling flag_wait, since stock flag_init runs inside flytrap() — not
    // main — so the flag isn't guaranteed to exist at level-init time.
    thread WatchDerRieseFlytrapPanel();

    // Steps 2-4: poll level.flytrap_counter and emit a step event each time it
    // ticks up. Engine is single-threaded so a ticked-past value would be missed
    // if we slept too long between checks; 0.5s easily covers human reaction time.
    prev = 0;
    while ( !IsDefined( level.flytrap_counter ) || level.flytrap_counter < 3 )
    {
        if ( IsDefined( level.flytrap_counter ) && level.flytrap_counter > prev )
        {
            // Fire one step event per integer tick (covers the rare case the
            // counter jumps by >1, though stock script increments by exactly 1).
            for ( i = prev + 1; i <= level.flytrap_counter && i <= 3; i++ )
            {
                stepKey = "t4_dr_flytrap_target_" + i;
                logprint( "[ZM-EE] Step fired: " + stepKey + "\n" );
                logprint( "GSE;ZW;easter_egg;step;" + stepKey + "\n" );
            }
            prev = level.flytrap_counter;
        }
        wait ( 0.5 );
    }

    // The 2→3 tick exits the while early so the final step never enters the loop
    // body. Flush any unobserved steps now (covers prev=2→3, plus pathological
    // multi-tick cases where counter jumped >1 across the exit boundary).
    for ( i = prev + 1; i <= 3; i++ )
    {
        stepKey = "t4_dr_flytrap_target_" + i;
        logprint( "[ZM-EE] Step fired: " + stepKey + "\n" );
        logprint( "GSE;ZW;easter_egg;step;" + stepKey + "\n" );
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

// Panel-shot phase-start. Stock factory.gsc flag_set("hide_and_seek") inside
// flytrap() once the upgraded-weapon shot lands; block on the flag rather than
// hooking the entity directly since the panel target ent isn't named consistently.
WatchDerRieseFlytrapPanel()
{
    level endon( "intermission" );

    // Poll until flag_init has run. Stock flytrap() calls flag_init("hide_and_seek")
    // partway through level setup — calling flag_wait before that point would do
    // `!level.flag["hide_and_seek"]` on undefined and throw a runtime cast error.
    while ( !IsDefined( level.flag ) || !IsDefined( level.flag[ "hide_and_seek" ] ) )
    {
        wait ( 0.5 );
    }

    flag_wait( "hide_and_seek" );

    logprint( "[ZM-EE] Step fired: t4_dr_flytrap_panel\n" );
    logprint( "GSE;ZW;easter_egg;step;t4_dr_flytrap_panel\n" );
}

/////////////////////////////////////////////////////////
// Easter Egg STEP detection — song-egg progression.
//
// Each supported stock T4 map has ONE song EE, modelled as a single
// completion step. Der Riese is the exception: 3 distinct meteor stones
// to find, modelled as 3 steps.
//
//   • Verrückt (nazi_zombie_asylum): press E on `toilet` 3x. Stock
//     toilet_useage() sets level.eggs=1 + setmusicstate("eggs") on the
//     3rd trigger. Poll for level.eggs == 1.
//
//   • Shi No Numa (nazi_zombie_sumpf): press E on `toilet` (the phone)
//     4x — off-hook + dial 9-1-1. Stock sets level.eggs=1 + setmusic-
//     state("eggs") after the dial sequence. Poll for level.eggs == 1.
//
//   • Der Riese (nazi_zombie_factory): three meteor USE-triggers,
//     unchanged from prior implementation.
//
//   • Nacht der Untoten (nazi_zombie_prototype): NOT supported. Stock's
//     kzmb radio damage path is broken on Pluto T4 dedicated servers —
//     the entity exists but never receives the "damage" notify, so no
//     reliable hook is available. Verified empirically; map omitted.
//
// All paths gate on first-player-connect: Pluto T4 dedicated servers
// pause level-time when no players are connected, so 3-second waits
// effectively block forever on an empty lobby and stock entity init
// may complete after our level-init thread starts.
//
// Custom maps that don't use these entity names silently no-op.
/////////////////////////////////////////////////////////
WaitForEasterEggSteps()
{
    level endon( "intermission" );

    // Pluto T4 dedi: level-time only ticks with players connected. Block until
    // the first one shows up so subsequent waits / getent calls behave normally.
    while ( getplayers().size == 0 )
    {
        wait ( 1 );
    }

    switch ( level.script )
    {
        case "nazi_zombie_asylum":    HookEggsFlagSong( "t4_vr_song" ); return;
        case "nazi_zombie_sumpf":     HookEggsFlagSong( "t4_sh_song" ); return;
        case "nazi_zombie_factory":   HookDerRieseMeteors();            return;
        default:
            logprint( "[ZM-EE] No step watcher configured for map=" + level.script + "\n" );
            return;
    }
}

// Verrückt + Shi No Numa — both stock GSCs set level.eggs=1 +
// setmusicstate("eggs") at the moment the song trigger fires (after the 3rd
// toilet press on Verrückt, after the dial sequence on Shi No). Polling
// level.eggs is map-agnostic and survives any GSC trigger-sequence quirks.
HookEggsFlagSong( stepKey )
{
    level endon( "intermission" );

    logprint( "[ZM-EE] Step watcher armed: " + stepKey + " (polling level.eggs)\n" );

    // 0.5s matches the cadence used by WatchDerRieseFlytrapPanel/flytrap_counter
    // — well within human reaction time, low CPU cost.
    while ( !IsDefined( level.eggs ) || level.eggs != 1 )
    {
        wait ( 0.5 );
    }

    logprint( "[ZM-EE] Step fired: " + stepKey + "\n" );
    logprint( "GSE;ZW;easter_egg;step;" + stepKey + "\n" );
}

// Use-trigger path (Der Riese — meteor stones, press E to interact).
// Stock nazi_zombie_factory::main spawns three meteor_egg() threads on
// targetnames meteor_one / meteor_two / meteor_three, each emitting
// "trigger" exactly once when used.
HookDerRieseMeteors()
{
    level endon( "intermission" );

    targetNames = [];
    targetNames[0] = "meteor_one";
    targetNames[1] = "meteor_two";
    targetNames[2] = "meteor_three";

    // Per-target poll because stock factory::main runs the meteor_egg setup
    // alongside other level scripts; entity availability isn't strictly ordered.
    for ( i = 0; i < targetNames.size; i++ )
    {
        thread HookOneDerRieseMeteor( targetNames[i], i + 1 );
    }
}

HookOneDerRieseMeteor( targetName, oneBasedIndex )
{
    level endon( "intermission" );

    trig = undefined;
    for ( attempt = 0; attempt < 30; attempt++ )
    {
        trig = getent( targetName, "targetname" );
        if ( IsDefined( trig ) )
        {
            break;
        }
        wait ( 1 );
    }

    if ( !IsDefined( trig ) )
    {
        logprint( "[ZM-EE] Der Riese meteor not found: " + targetName + " (custom map?)\n" );
        return;
    }

    stepKey = "t4_dr_meteor_" + oneBasedIndex;
    logprint( "[ZM-EE] Step watcher armed: " + stepKey + " target=" + targetName + "\n" );

    // Stock script ALSO hooks waittill("trigger", player) on this entity to
    // increment level.meteor_counter. waittill is broadcast — both threads
    // receive the notify, so we don't interfere with the stock counter logic.
    trig waittill( "trigger" );

    logprint( "[ZM-EE] Step fired: " + stepKey + "\n" );
    logprint( "GSE;ZW;easter_egg;step;" + stepKey + "\n" );
}

/////////////////////////////////////////////////////////
// PWR — Map power state monitoring (T4)
/////////////////////////////////////////////////////////
//
// T4 has no unified "power_on" flag (the T5/T6 _zm.gsc system doesn't exist
// here). Detection instead piggybacks on the per-perk activation notifies
// fired from each perk machine when power comes online — every T4 zombie
// map with power (Verrückt, Shi No Numa, Der Riese) fires
// "specialty_quickrevive_power_on" since QR is universal across them. Nacht
// has no perks at all, so the notify never fires there — correct behaviour.
//
// One-shot dedup via a level flag — multiple perk notifies fire in sequence
// when the master switch is hit; we want a single power_on event per match.
// T4 has no power-off mechanic; only the on side is implemented.
//
// Player attribution mirrors T5/T6: parallel use-trigger watcher records the
// activator on level for the most recent ~5s, applied to the power-on emit
// if recent. Falls back to world otherwise.
/////////////////////////////////////////////////////////

WatchPowerSwitches()
{
    level endon( "intermission" );

    wait ( 2 );

    candidates = [];
    // Stock names: Der Riese, Verruckt.
    candidates[0] = "use_power_switch";
    candidates[1] = "use_master_switch";
    candidates[2] = "power_switch_trig";
    candidates[3] = "power_button";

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

    // Shi No Numa has no power: there the notify only means that the randomly placed Quick
    // Revive machine was revealed.
    if ( IsDefined( level.script ) && level.script == "nazi_zombie_sumpf" )
    {
        return;
    }

    if ( IsDefined( level.flag ) && IsDefined( level.flag[ "electricity_on" ] ) )
    {
        // Der Riese sets this on the press; its perk notifies follow later.
        flag_wait( "electricity_on" );
    }
    else
    {
        // Verruckt. Nacht has no power and never notifies this.
        level waittill( "specialty_quickrevive_power_on" );
    }

    // Let WatchSinglePowerSwitch record who pressed first.
    wait ( 0.05 );

    if ( IsDefined( level._iw4m_power_emitted ) && level._iw4m_power_emitted )
    {
        return;
    }
    level._iw4m_power_emitted = true;

    activator = undefined;
    if ( IsDefined( level._iw4m_power_activator ) && IsDefined( level._iw4m_power_activator_time ) )
    {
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

// How many zombies the round still has to spawn. Der Riese may mix dogs into a normal round, and on each
// try it takes one off level.zombie_total for every neighbouring zone, whether or not a dog spawns.
ZombiesToSpawn()
{
    remaining = level.zombie_total;
    if ( IsDefined( level.zm_stats_wrongly_taken ) )
    {
        remaining += level.zm_stats_wrongly_taken;
    }
    if ( remaining < 0 )
    {
        return 0;
    }
    return remaining;
}

// Works out how much was wrongly taken off level.zombie_total: whatever it drops by beyond the zombies
// that spawned. Only runs where dogs can be mixed in; in a dog round the count is right.
WatchMixedRounds()
{
    level endon( "intermission" );
    level.zm_stats_wrongly_taken = 0;
    last_round = 0;
    last_total = 0;
    while ( true )
    {
        wait( 0.25 );
        if ( !IsDefined( level.mixed_rounds_enabled ) || !level.mixed_rounds_enabled
            || !IsDefined( level.zombie_total ) || !IsDefined( level.round_number ) )
        {
            continue;
        }

        dogs = GetAISpeciesArray( "all", "dog" );
        for ( i = 0; i < dogs.size; i++ )
        {
            dogs[i].zm_stats_seen = true;
        }

        spawned = 0;
        zombies = GetAIArray( "axis" );
        for ( i = 0; i < zombies.size; i++ )
        {
            if ( !IsDefined( zombies[i].zm_stats_seen ) )
            {
                zombies[i].zm_stats_seen = true;
                spawned++;
            }
        }

        dog_round = IsDefined( level.flag ) && IsDefined( level.flag[ "dog_round" ] ) && level.flag[ "dog_round" ];
        dropped = last_total - level.zombie_total;
        last_total = level.zombie_total;
        if ( level.round_number != last_round || dog_round )
        {
            last_round = level.round_number;
            level.zm_stats_wrongly_taken = 0;
        }
        else if ( dropped > spawned )
        {
            level.zm_stats_wrongly_taken += dropped - spawned;
        }
    }
}

// Periodic emission of (round, zombies-remaining-to-spawn, currently-alive). Lets
// the live modal compute true "zombies cleared" = budget - remaining - alive,
// which captures trap kills / environmental kills / friendly grenade splash —
// all things that don't credit to a player's kill count but still reduce the
// round's spawn pool. Without this, live SPH would systematically over-estimate
// pace on trap-heavy strategies (Verruckt electric trap, Der Riese teleporters).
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
        remaining = ZombiesToSpawn();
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
