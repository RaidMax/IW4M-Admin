/*********************************************************************************
 * The commands that work the same way in every game. What differs is in         *
 * level.overrideMethods, or replaced by the game's own script, which also adds  *
 * the commands that only that game has.                                         *
 *                                                                               *
 * Every command gets the event, with event.origin as who used it, and its data. *
 * self is that player, or the target if it was added to run as the target.      *
 *********************************************************************************/

Init()
{
    thread Setup();
}

Setup()
{
    level endon( "game_ended" );

    level waittill( level.notifyTypes.sharedFunctionsInitialized );

    SetDefault( level.commonFunctions.setInvulnerable, ::_SetInvulnerable );
    SetDefault( level.commonFunctions.hurt,            ::_Hurt );
    SetDefault( level.commonFunctions.setThirdPerson,  ::_SetThirdPerson );
    SetDefault( level.commonFunctions.setNoClip,       ::_SetNoClip );
    SetDefault( level.commonFunctions.showAlert,       ::_ShowAlert );

    AddDefaultCommand( "GiveWeapon",   true,  ::GiveWeaponImpl );
    AddDefaultCommand( "TakeWeapons",  true,  ::TakeWeaponsImpl );
    AddDefaultCommand( "GiveAmmo",     true,  ::GiveAmmoImpl );
    AddDefaultCommand( "Heal",         true,  ::HealImpl );
    AddDefaultCommand( "God",          true,  ::GodImpl );
    AddDefaultCommand( "Hide",         false, ::HideImpl );
    AddDefaultCommand( "NoClip",       false, ::NoClipImpl );
    AddDefaultCommand( "LockControls", true,  ::LockControlsImpl );
    AddDefaultCommand( "FreezeAll",    false, ::FreezeAllImpl );
    AddDefaultCommand( "Slap",         true,  ::SlapImpl );
    AddDefaultCommand( "SetSpeed",     true,  ::SetSpeedImpl );
    AddDefaultCommand( "Kill",         true,  ::KillImpl );
    AddDefaultCommand( "Alert",        true,  ::AlertImpl );
    AddDefaultCommand( "Where",        true,  ::WhereImpl );
    AddDefaultCommand( "Goto",         false, ::GotoImpl );
    AddDefaultCommand( "PlayerToMe",   true,  ::PlayerToMeImpl );
    AddDefaultCommand( "Return",       true,  ::ReturnImpl );

    // the game's own script has said by then which mode it is
    wait ( 0.05 );

    // these need teams, which only multiplayer has
    if ( !IsZombies() )
    {
        AddDefaultCommand( "SwitchTeams",  true,  ::SwitchTeamsImpl );
        AddDefaultCommand( "SetSpectator", true,  ::SetSpectatorImpl );
        AddDefaultCommand( "Spectate",     false, ::SpectateImpl );
        AddDefaultCommand( "BalanceTeams", false, ::BalanceTeamsImpl );
        AddDefaultCommand( "EndRound",     false, ::EndRoundImpl );
    }

    if ( GetDvarInt( level.commonKeys.enabled ) == 1 )
    {
        thread OnPlayerConnect();
    }
}

SetDefault( name, method )
{
    if ( !IsDefined( level.overrideMethods[name] ) )
    {
        level.overrideMethods[name] = method;
    }
}

AddDefaultCommand( name, shouldRunAsTarget, callback )
{
    scripts\_integration_base::AddClientCommand( name, shouldRunAsTarget, callback, false );
}

IsZombies()
{
    return level.eventTypes.gameEnd == "end_game";
}

//////////////////////////////////
// What is switched on for a player
/////////////////////////////////

OnPlayerConnect()
{
    level endon( level.eventTypes.gameEnd );

    for ( ;; )
    {
        level waittill( level.eventTypes.connect, player );
        player thread OnPlayerSpawned();
    }
}

OnPlayerSpawned()
{
    self endon( level.eventTypes.disconnect );

    for ( ;; )
    {
        self waittill( level.eventTypes.spawned );
        self thread RestoreAfterSpawn();
    }
}

// A new life starts without them, but controls stay locked until an admin unlocks them
RestoreAfterSpawn()
{
    self endon( level.eventTypes.disconnect );
    self endon( "death" );

    wait ( 0.1 );

    state = self StateOf();
    
    if ( state.isNoClipped )
    {
        self ApplyNoClip( false );
    }

    if ( state.isHidden )
    {
        self ApplyHidden( false );
    }

    state.isGod = false;

    if ( state.isInvulnerable )
    {
        state.isInvulnerable = false;
        self [[level.overrideMethods[level.commonFunctions.setInvulnerable]]]( false );
    }

    self UpdateInvulnerable();

    if ( state.isLocked )
    {
        self FreezeControls( true );
    }
}

StateOf()
{
    if ( !IsDefined( self.integrationState ) )
    {
        state = SpawnStruct();
        state.isGod = false;
        state.isHidden = false;
        state.isIgnored = false;
        state.isNoClipped = false;
        state.isLocked = false;
        state.isInvulnerable = false;
        self.integrationState = state;
    }

    return self.integrationState;
}

// Several commands protect a player, and one that ends must not take it from the others
UpdateInvulnerable()
{
    state = self StateOf();
    shouldBe = state.isGod || state.isHidden || state.isNoClipped || state.isLocked;

    if ( shouldBe == state.isInvulnerable )
    {
        return;
    }

    state.isInvulnerable = shouldBe;
    self [[level.overrideMethods[level.commonFunctions.setInvulnerable]]]( shouldBe );
}

ApplyHidden( isHidden )
{
    state = self StateOf();
    state.isHidden = isHidden;
    self UpdateVisible();
    self UpdateInvulnerable();
}

ApplyNoClip( isNoClipped )
{
    state = self StateOf();
    state.isNoClipped = isNoClipped;
    self [[level.overrideMethods[level.commonFunctions.setNoClip]]]( isNoClipped );
    self UpdateVisible();
    self UpdateInvulnerable();
}

UpdateVisible()
{
    state = self StateOf();
    isHidden = state.isHidden || state.isNoClipped;

    if ( isHidden )
    {
        self Hide();
    }
    else
    {
        self Show();
    }

    self [[level.overrideMethods[level.commonFunctions.setThirdPerson]]]( isHidden );

    // zombies would still find somebody they cannot see
    if ( state.isIgnored != isHidden && IsDefined( level.integrationZombies ) && IsDefined( level.integrationZombies.setIgnored ) )
    {
        state.isIgnored = isHidden;
        self [[level.integrationZombies.setIgnored]]( isHidden );
    }
}

//////////////////////////////////
// What a game can replace
/////////////////////////////////

// for games without a function for it
_SetInvulnerable( isInvulnerable )
{
    if ( isInvulnerable )
    {
        self.integrationMaxHealth = self.maxhealth;
        self.maxhealth = 99999;
    }
    else if ( IsDefined( self.integrationMaxHealth ) )
    {
        self.maxhealth = self.integrationMaxHealth;
    }

    self.health = self.maxhealth;
}

_Hurt( damage )
{
    if ( damage >= self.health )
    {
        self Suicide();
        return;
    }

    self.health = self.health - damage;
}

_SetThirdPerson( isThirdPerson )
{
    self SetClientDvar( "sv_cheats", 1 );
    self SetClientDvar( "cg_thirdperson", int( isThirdPerson ) );
    self SetClientDvar( "sv_cheats", 0 );
}

_ShowAlert( title, message )
{
    self IPrintLnBold( "^1" + title + ": ^7" + message );
}

// Few games let a player fly, so they ride on something invisible that goes where they look
_SetNoClip( isNoClipped )
{
    self notify( "integration_noclip" );

    if ( isNoClipped )
    {
        self thread FlyAround();
    }
}

FlyAround()
{
    // the games do not all have the same functions for it
    carrier = self [[level.overrideMethods[level.commonFunctions.carryPlayer]]]();
    self DisableWeapons();
    self IPrintLn( "Hold ^3fire^7 to fly, ^3melee^7 as well to go faster, or ^3grenade^7 to go back" );

    self thread FlyWithCarrier( carrier );
    self scripts\_integration_shared::_WaitTillAnyTimeout( 86400, "integration_noclip", "death", "disconnect" );

    // the player may have left
    if ( IsDefined( self ) )
    {
        self Unlink();
        self EnableWeapons();
    }

    carrier notify( "stop_flying" );
    carrier Delete();
}

FlyWithCarrier( carrier )
{
    carrier endon( "stop_flying" );
    self endon( "disconnect" );
    self endon( "death" );

    for ( ;; )
    {
        speed = 0;

        if ( self AttackButtonPressed() )
        {
            speed = 40;
        }
        else if ( self FragButtonPressed() )
        {
            speed = -40;
        }

        if ( self MeleeButtonPressed() )
        {
            speed = speed * 3;
        }

        if ( speed != 0 )
        {
            forward = AnglesToForward( self GetPlayerAngles() );
            carrier MoveTo( carrier.origin + ( forward[0] * speed, forward[1] * speed, forward[2] * speed ), 0.1 );
        }

        wait ( 0.05 );
    }
}

//////////////////////////////////
// Command Implementations
/////////////////////////////////

NameOf( player )
{
    return scripts\_integration_base::PlayerName( player );
}

// Tells whoever used the command, and the player it was used on, if that is somebody else
TellBoth( event, toOrigin, toTarget )
{
    scripts\_integration_base::Reply( event, toOrigin );

    if ( IsDefined( toTarget ) && ( !IsDefined( event.origin ) || self != event.origin ) )
    {
        self IPrintLnBold( toTarget );
    }
}

// Whoever uses it is told whose it is, if that is somebody else
TellToggled( event, name, isOn )
{
    message = name + " is " + OnOff( isOn );

    if ( IsDefined( event.origin ) && self == event.origin )
    {
        scripts\_integration_base::Reply( event, message );
        return;
    }

    self TellBoth( event, message + "^7 for " + NameOf( self ), message );
}

// The player who was named, or else whoever used it. Versions of IW4MAdmin before 3.0 never name one here
GetNamedOrSelf( event )
{
    if ( IsDefined( event.target ) )
    {
        return event.target;
    }

    return self;
}

CheckAlive( event )
{
    if ( IsPlayer( self ) && IsAlive( self ) )
    {
        return true;
    }

    if ( IsPlayer( self ) && IsDefined( event.origin ) && self == event.origin )
    {
        scripts\_integration_base::Reply( event, "You are not alive" );
    }
    else if ( IsPlayer( self ) )
    {
        scripts\_integration_base::Reply( event, NameOf( self ) + "^7 is not alive" );
    }

    return false;
}

OnOff( isOn )
{
    if ( isOn )
    {
        return "^2on";
    }

    return "^1off";
}

GiveWeaponImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    self GiveWeapon( data["weaponName"] );
    self SwitchToWeapon( data["weaponName"] );
    self TellBoth( event, NameOf( self ) + "^7 has been given ^5" + data["weaponName"], "You have been given a new weapon" );
}

TakeWeaponsImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    self TakeAllWeapons();
    self TellBoth( event, "Took weapons from " + NameOf( self ), "All your weapons have been taken" );
}

GiveAmmoImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    weapons = self [[level.overrideMethods[level.commonFunctions.getWeapons]]]();

    for ( i = 0; i < weapons.size; i++ )
    {
        self GiveMaxAmmo( weapons[i] );
    }

    self TellBoth( event, "Refilled the ammo of " + NameOf( self ), "Your ammo has been refilled" );
}

HealImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    self.health = self.maxhealth;
    self TellBoth( event, "Healed " + NameOf( self ), "You have been healed" );
}

GodImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    state = self StateOf();
    state.isGod = !state.isGod;
    self UpdateInvulnerable();
    self TellToggled( event, "God mode", state.isGod );
}

HideImpl( event, data )
{
    player = self GetNamedOrSelf( event );
    player ToggleHidden( event );
}

ToggleHidden( event )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    state = self StateOf();
    self ApplyHidden( !state.isHidden );
    self TellToggled( event, "Hide", state.isHidden );
}

NoClipImpl( event, data )
{
    player = self GetNamedOrSelf( event );
    player ToggleNoClip( event );
}

ToggleNoClip( event )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    state = self StateOf();
    self ApplyNoClip( !state.isNoClipped );
    self TellToggled( event, "NoClip", state.isNoClipped );
}

LockControlsImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    state = self StateOf();
    self ApplyLocked( !state.isLocked );

    if ( state.isLocked )
    {
        self [[level.overrideMethods[level.commonFunctions.showAlert]]]( "Alert", "You have been frozen!" );
        self TellBoth( event, NameOf( self ) + "^7's controls are locked" );
    }
    else
    {
        self TellBoth( event, NameOf( self ) + "^7's controls are unlocked", "You can move again" );
    }
}

ApplyLocked( isLocked )
{
    state = self StateOf();
    state.isLocked = isLocked;
    self FreezeControls( isLocked );
    self UpdateInvulnerable();
}

// Everybody but whoever used it. Those who join later can move
FreezeAllImpl( event, data )
{
    if ( !IsDefined( level.integrationFrozen ) )
    {
        level.integrationFrozen = false;
    }

    level.integrationFrozen = !level.integrationFrozen;

    players = scripts\_integration_base::GetAllPlayers();

    for ( i = 0; i < players.size; i++ )
    {
        player = players[i];

        if ( IsDefined( event.origin ) && player == event.origin )
        {
            continue;
        }

        player ApplyLocked( level.integrationFrozen );
    }

    scripts\_integration_base::Reply( event, "Freeze for everybody else is " + OnOff( level.integrationFrozen ) );
}

SlapImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    damage = 0;

    if ( IsDefined( data["damage"] ) )
    {
        damage = int( data["damage"] );
    }

    self SetVelocity( ( RandomIntRange( -300, 300 ), RandomIntRange( -300, 300 ), 300 ) );

    if ( damage > 0 )
    {
        self [[level.overrideMethods[level.commonFunctions.hurt]]]( damage );
    }

    self TellBoth( event, "Slapped " + NameOf( self ), "You have been slapped" );
}

SetSpeedImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    percent = int( data["percent"] );
    self notify( "integration_speed" );
    self SetMoveSpeedScale( percent / 100 );

    // the game sets its own again when the weapon changes
    if ( percent != 100 )
    {
        self thread KeepSpeed( percent / 100 );
    }

    self TellBoth( event, "The speed of " + NameOf( self ) + "^7 is ^5" + percent + " percent", "Your speed is now ^5" + percent + " percent" );
}

KeepSpeed( scale )
{
    self endon( level.eventTypes.disconnect );
    self endon( "integration_speed" );
    self endon( "death" );

    for ( ;; )
    {
        wait ( 0.25 );
        self SetMoveSpeedScale( scale );
    }
}

KillImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    // nothing kills a protected player
    state = self StateOf();
    state.isGod = false;
    state.isHidden = false;
    state.isLocked = false;

    if ( state.isNoClipped )
    {
        self ApplyNoClip( false );
    }

    self UpdateInvulnerable();
    self Suicide();
    self TellBoth( event, "You killed " + NameOf( self ), "You were killed by an admin" );
}

AlertImpl( event, data )
{
    self [[level.overrideMethods[level.commonFunctions.showAlert]]]( data["alertType"], data["message"] );
    self TellBoth( event, "Sent alert to " + NameOf( self ) );
}

WhereImpl( event, data )
{
    scripts\_integration_base::Reply( event, NameOf( self ) + "^7 is at ^5" + int( self.origin[0] ) + " " + int( self.origin[1] ) + " " + int( self.origin[2] ) );
}

GotoImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    if ( IsDefined( event.target ) )
    {
        if ( !IsAlive( event.target ) )
        {
            scripts\_integration_base::Reply( event, NameOf( event.target ) + "^7 is not alive" );
            return;
        }

        self MoveAndRemember( event.target.origin );
        scripts\_integration_base::Reply( event, "Moved to " + NameOf( event.target ) );
        return;
    }

    if ( !IsDefined( data["x"] ) || !IsDefined( data["y"] ) || !IsDefined( data["z"] ) )
    {
        scripts\_integration_base::Reply( event, "That player is not in the game" );
        return;
    }

    self MoveAndRemember( ( int( data["x"] ), int( data["y"] ), int( data["z"] ) ) );
    scripts\_integration_base::Reply( event, "Moved to " + data["x"] + " " + data["y"] + " " + data["z"] );
}

PlayerToMeImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    if ( !IsDefined( event.origin ) || !IsAlive( event.origin ) )
    {
        scripts\_integration_base::Reply( event, "You are not alive" );
        return;
    }

    self MoveAndRemember( event.origin.origin );
    self TellBoth( event, "Moved " + NameOf( self ) + "^7 here", "You have been moved to " + NameOf( event.origin ) );
}

ReturnImpl( event, data )
{
    if ( !self CheckAlive( event ) )
    {
        return;
    }

    if ( !IsDefined( self.integrationReturn ) )
    {
        scripts\_integration_base::Reply( event, NameOf( self ) + "^7 was not moved anywhere" );
        return;
    }

    self MoveAndRemember( self.integrationReturn );
    self TellBoth( event, "Moved " + NameOf( self ) + "^7 back", "You have been moved back" );
}

// Where they were before can be returned to, so that returning twice goes back and forth
MoveAndRemember( position )
{
    self.integrationReturn = self.origin;
    self SetOrigin( position );
}

// Returns if it worked, as servers can forbid it
JoinTeam( team )
{
    if ( !IsDefined( self.pers["team"] ) || self.pers["team"] != team )
    {
        self [[level.overrideMethods[level.commonFunctions.changeTeam]]]( team );
        wait ( 0.05 );
    }

    return IsDefined( self.pers["team"] ) && self.pers["team"] == team;
}

SwitchTeamsImpl( event, data )
{
    team = "allies";

    if ( self [[level.overrideMethods[level.commonFunctions.getClientTeam]]]() == "allies" )
    {
        team = "axis";
    }

    self IPrintLnBold( "You are being team switched" );
    wait ( 2 );

    if ( !IsDefined( self ) )
    {
        return;
    }

    if ( !self JoinTeam( team ) )
    {
        scripts\_integration_base::Reply( event, "The server does not let " + NameOf( self ) + "^7 switch teams" );
        return;
    }

    scripts\_integration_base::Reply( event, NameOf( self ) + "^7 switched to " + team );
}

SetSpectatorImpl( event, data )
{
    if ( IsDefined( self.pers["team"] ) && self.pers["team"] == "spectator" ) 
    {
        scripts\_integration_base::Reply( event, NameOf( self ) + "^7 is already spectating" );
        return;
    }

    if ( !self JoinTeam( "spectator" ) )
    {
        scripts\_integration_base::Reply( event, "The server does not let " + NameOf( self ) + "^7 spectate" );
        return;
    }

    self TellBoth( event, NameOf( self ) + "^7 has been moved to spectator", "You have been moved to spectator" );
}

SpectateImpl( event, data )
{
    if ( !IsDefined( event.target ) || !IsPlayer( self ) || event.target == self )
    {
        scripts\_integration_base::Reply( event, "There is nobody to spectate" );
        return;
    }

    if ( !IsAlive( event.target ) )
    {
        scripts\_integration_base::Reply( event, NameOf( event.target ) + "^7 is not alive" );
        return;
    }

    if ( !self JoinTeam( "spectator" ) )
    {
        scripts\_integration_base::Reply( event, "The server does not let you spectate" );
        return;
    }

    wait ( 0.5 );

    if ( !IsDefined( self ) || !IsDefined( event.target ) )
    {
        return;
    }

    self AllowSpectateTeam( "allies", true );
    self AllowSpectateTeam( "axis", true );
    self AllowSpectateTeam( "none", true );
    self AllowSpectateTeam( "freelook", true );

    number = event.target GetEntityNumber();
    scripts\_integration_base::Reply( event, "Spectating " + NameOf( event.target ) );

    // only until the view is there, so that the next player can be chosen as usual
    self.spectatorclient = number;
    self.forcespectatorclient = number;
    wait ( 1 );

    if ( IsDefined( self ) )
    {
        self.spectatorclient = -1;
        self.forcespectatorclient = -1;
    }
}

BalanceTeamsImpl( event, data )
{
    if ( ![[level.overrideMethods[level.commonFunctions.getTeamBased]]]() )
    {
        scripts\_integration_base::Reply( event, "There are no teams in this mode" );
        return;
    }

    if ( !IsDefined( scripts\_integration_shared::GetSmallerTeam( 1 ) ) )
    {
        scripts\_integration_base::Reply( event, "The teams are already balanced" );
        return;
    }

    moved = 0;

    while ( moved < 9 && IsDefined( scripts\_integration_shared::GetSmallerTeam( 1 ) ) )
    {
        if ( !scripts\_integration_shared::SwapOneClient() )
        {
            break;
        }

        moved++;
        wait ( 0.2 );
    }

    if ( moved == 0 )
    {
        scripts\_integration_base::Reply( event, "Nobody can be moved right now" );
        return;
    }

    scripts\_integration_base::Reply( event, "Moved ^5" + moved + "^7 to balance the teams" );
}

// As if its time was up, so a mode with rounds goes on with the next one
EndRoundImpl( event, data )
{
    if ( !IsDefined( level.onTimeLimit ) )
    {
        scripts\_integration_base::Reply( event, "This mode has no end to go to" );
        return;
    }

    scripts\_integration_base::Reply( event, "Ending the round" );
    level thread [[level.onTimeLimit]]();
}
