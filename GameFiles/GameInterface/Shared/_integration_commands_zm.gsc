/*********************************************************************************
 * The commands that only zombies has, for World at War, Black Ops and Black     *
 * Ops II. It does nothing in multiplayer.                                       *
 *                                                                               *
 * The maps do not all come with the same scripts, so a game's own script puts   *
 * the functions it found into level.integrationZombies. A command without its   *
 * function tells that it is not available.                                      *
 *********************************************************************************/

Init()
{
    thread Setup();
}

Setup()
{
    level endon( "end_game" );

    level waittill( level.notifyTypes.gameFunctionsInitialized );

    if ( !IsDefined( level.integrationZombies ) )
    {
        return;
    }

    AddZombiesCommand( "Revive",       true,  ::ReviveImpl );
    AddZombiesCommand( "Respawn",      true,  ::RespawnImpl );
    AddZombiesCommand( "GivePoints",   true,  ::GivePointsImpl );
    AddZombiesCommand( "GivePerk",     true,  ::GivePerkImpl );
    AddZombiesCommand( "SpawnPowerup", true,  ::SpawnPowerupImpl );
    AddZombiesCommand( "TurnOnPower",  false, ::TurnOnPowerImpl );
    AddZombiesCommand( "OpenDoors",    false, ::OpenDoorsImpl );
    AddZombiesCommand( "SetRound",     false, ::SetRoundImpl );
}

AddZombiesCommand( name, shouldRunAsTarget, callback )
{
    scripts\_integration_base::AddClientCommand( name, shouldRunAsTarget, callback, false );
}

NameOf( player )
{
    return scripts\_integration_base::PlayerName( player );
}

ReplyTo( event, message )
{
    scripts\_integration_base::Reply( event, message );
}

ReplyNotHere( event )
{
    ReplyTo( event, "That is not available on this map" );
}

// The game's functions want a player, even if the command came from the web front
GetSomePlayer( event )
{
    if ( IsDefined( event.origin ) && IsPlayer( event.origin ) )
    {
        return event.origin;
    }

    if ( IsDefined( event.target ) )
    {
        return event.target;
    }

    players = scripts\_integration_base::GetAllPlayers();
    return players[0];
}

ReviveImpl( event, data )
{
    if ( !IsDefined( level.integrationZombies.revive ) )
    {
        ReplyNotHere( event );
        return;
    }

    if ( !IsDefined( self.revivetrigger ) )
    {
        ReplyTo( event, NameOf( self ) + "^7 is not down" );
        return;
    }

    self thread [[level.integrationZombies.revive]]( GetSomePlayer( event ) );
    ReplyTo( event, "Revived " + NameOf( self ) );
}

RespawnImpl( event, data )
{
    if ( self.sessionstate != "spectator" )
    {
        ReplyTo( event, NameOf( self ) + "^7 is not waiting to respawn" );
        return;
    }

    // the game sets it when it first lets somebody respawn after a round
    if ( !IsDefined( level.custom_spawnPlayer ) )
    {
        level.custom_spawnPlayer = level.integrationZombies.respawn;
    }

    if ( !IsDefined( level.custom_spawnPlayer ) )
    {
        ReplyNotHere( event );
        return;
    }

    self [[level.spawnPlayer]]();
    ReplyTo( event, "Respawned " + NameOf( self ) );
}

GivePointsImpl( event, data )
{
    if ( !IsDefined( level.integrationZombies.addPoints ) )
    {
        ReplyNotHere( event );
        return;
    }

    points = int( data["points"] );

    if ( self.score + points < 0 )
    {
        points = 0 - self.score;
    }

    self [[level.integrationZombies.addPoints]]( points );

    if ( points < 0 )
    {
        ReplyTo( event, "Took ^5" + ( 0 - points ) + "^7 points from " + NameOf( self ) );
        return;
    }

    ReplyTo( event, "Gave ^5" + points + "^7 points to " + NameOf( self ) );
}

GivePerkImpl( event, data )
{
    if ( !IsDefined( level.integrationZombies.givePerk ) )
    {
        ReplyNotHere( event );
        return;
    }

    if ( !IsAlive( self ) || IsDefined( self.revivetrigger ) )
    {
        ReplyTo( event, NameOf( self ) + "^7 is not alive" );
        return;
    }

    perk = GetPerk( data["perk"] );

    if ( !IsPerkOnMap( perk ) )
    {
        ReplyTo( event, "This map has no perk called ^5" + data["perk"] );
        return;
    }

    if ( self HasPerk( perk ) )
    {
        ReplyTo( event, NameOf( self ) + "^7 already has it" );
        return;
    }

    self thread [[level.integrationZombies.givePerk]]( perk );
    ReplyTo( event, "Gave ^5" + data["perk"] + "^7 to " + NameOf( self ) );
}

GetPerk( name )
{
    switch ( ToLower( name ) )
    {
        case "jug":
        case "jugg":
        case "juggernog":
            return "specialty_armorvest";
        case "revive":
        case "quickrevive":
            return "specialty_quickrevive";
        case "speed":
        case "speedcola":
            return "specialty_fastreload";
        case "doubletap":
            return "specialty_rof";
        case "stamin":
        case "staminup":
            return "specialty_longersprint";
        case "phd":
        case "flopper":
            return "specialty_flakjacket";
        case "deadshot":
            return "specialty_deadshot";
        case "mulekick":
            return "specialty_additionalprimaryweapon";
    }

    return name;
}

IsPerkOnMap( perk )
{
    machines = GetEntArray( "zombie_vending", "targetname" );

    for ( i = 0; i < machines.size; i++ )
    {
        if ( IsDefined( machines[i].script_noteworthy ) && machines[i].script_noteworthy == perk )
        {
            return true;
        }
    }

    // Origins has most of its perks in a machine that gives a random one
    if ( IsDefined( level._random_perk_machine_perk_list ) )
    {
        for ( i = 0; i < level._random_perk_machine_perk_list.size; i++ )
        {
            if ( level._random_perk_machine_perk_list[i] == perk )
            {
                return true;
            }
        }
    }

    return false;
}

SpawnPowerupImpl( event, data )
{
    if ( !IsDefined( level.integrationZombies.dropPowerup ) || !IsDefined( level.zombie_powerups ) )
    {
        ReplyNotHere( event );
        return;
    }

    powerup = GetPowerup( data["powerup"] );

    if ( !IsDefined( level.zombie_powerups[powerup] ) )
    {
        names = GetArrayKeys( level.zombie_powerups );
        list = "";

        for ( i = 0; i < names.size; i++ )
        {
            list = list + " " + names[i];
        }

        ReplyTo( event, "This map has:^5" + list );
        return;
    }

    level thread [[level.integrationZombies.dropPowerup]]( powerup, self.origin );
    ReplyTo( event, "Dropped ^5" + powerup + "^7 at " + NameOf( self ) );
}

GetPowerup( name )
{
    switch ( ToLower( name ) )
    {
        case "ammo":
        case "maxammo":
            return "full_ammo";
        case "instakill":
            return "insta_kill";
        case "doublepoints":
            return "double_points";
        case "firesale":
            return "fire_sale";
        case "deathmachine":
            return "minigun";
    }

    return name;
}

TurnOnPowerImpl( event, data )
{
    if ( IsDefined( level.flag ) && IsDefined( level.flag["power_on"] ) && level.flag["power_on"] )
    {
        ReplyTo( event, "The power is already on" );
        return;
    }

    names = strtok( "use_elec_switch use_power_switch use_master_switch", " " );
    found = false;

    for ( i = 0; i < names.size; i++ )
    {
        switches = GetEntArray( names[i], "targetname" );

        for ( j = 0; j < switches.size; j++ )
        {
            switches[j] notify( "trigger", GetSomePlayer( event ) );
            found = true;
        }
    }

    if ( !found && IsDefined( level.integrationZombies.setFlag ) && IsDefined( level.flag ) && IsDefined( level.flag["power_on"] ) )
    {
        level [[level.integrationZombies.setFlag]]( "power_on" );
        found = true;
    }

    if ( !found )
    {
        ReplyNotHere( event );
        return;
    }

    ReplyTo( event, "Turned the power on" );
}

OpenDoorsImpl( event, data )
{
    player = GetSomePlayer( event );
    before = player.score;

    // Doors on World at War only open for somebody who can pay and holds use
    if ( level.integrationZombies.doorsNeedUse )
    {
        ReplyTo( event, "Hold ^3use^7 to open all doors" );

        for ( i = 0; i < 100 && !player UseButtonPressed(); i++ )
        {
            wait ( 0.1 );

            if ( !IsDefined( player ) )
            {
                return;
            }
        }

        if ( !player UseButtonPressed() )
        {
            return;
        }

        player.score = 1000000;
    }

    SetDvar( "zombie_unlock_all", 1 );
    names = strtok( "zombie_door zombie_airlock_buy zombie_debris", " " );
    count = 0;

    for ( i = 0; i < names.size; i++ )
    {
        doors = GetEntArray( names[i], "targetname" );

        for ( j = 0; j < doors.size; j++ )
        {
            // others on the same door are gone once it is open
            if ( IsDefined( doors[j] ) )
            {
                doors[j] notify( "trigger", player );
                count++;
                wait ( 0.05 );
            }
        }
    }

    wait ( 1 );
    SetDvar( "zombie_unlock_all", 0 );

    if ( IsDefined( player ) && level.integrationZombies.doorsNeedUse )
    {
        player.score = before;
        player [[level.integrationZombies.addPoints]]( 0 );
    }

    if ( count == 0 )
    {
        ReplyTo( event, "There are no doors left to open" );
        return;
    }

    ReplyTo( event, "Opened the doors" );
}

SetRoundImpl( event, data )
{
    round = int( data["round"] );

    if ( IsDefined( level.integrationZombies.gotoRound ) )
    {
        ReplyTo( event, "Going to round ^5" + round );
        [[level.integrationZombies.gotoRound]]( round );
        return;
    }

    if ( round < 1 || !IsDefined( level.round_number ) || !IsDefined( level.integrationZombies.getEnemies ) )
    {
        ReplyNotHere( event );
        return;
    }

    ReplyTo( event, "Going to round ^5" + round );

    level.zombie_total = 0;

    if ( IsDefined( level.integrationZombies.setHealth ) )
    {
        [[level.integrationZombies.setHealth]]( round );
    }

    // the game goes on to the next round when nobody is left of this one
    level.round_number = round - 1;
    level notify( "kill_round" );

    for ( i = 0; i < 30 && level.round_number == round - 1; i++ )
    {
        wait ( 1 );
        enemies = [[level.integrationZombies.getEnemies]]();

        for ( j = 0; j < enemies.size; j++ )
        {
            if ( IsDefined( enemies[j] ) && IsAlive( enemies[j] ) )
            {
                enemies[j] DoDamage( enemies[j].health + 666, enemies[j].origin );
            }
        }
    }
}
