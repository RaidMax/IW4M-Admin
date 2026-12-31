Init()
{
    thread Setup();
}

Setup()
{
    level endon( "game_ended" );
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    level.eventBus.gamename = "T5";

    scripts\_integration_base::RegisterLogger( ::Log2Console );

    level.overrideMethods[level.commonFunctions.getTotalShotsFired] = ::GetTotalShotsFired;
    level.overrideMethods[level.commonFunctions.carryPlayer]        = ::CarryPlayer;
    level.overrideMethods[level.commonFunctions.hurt]               = ::Hurt;
    level.overrideMethods[level.commonFunctions.isBot]              = ::IsBotWrapper;
    level.overrideMethods[level.commonFunctions.getXuid]            = ::GetXuidWrapper;
    level.overrideMethods[level.commonFunctions.getWeapons]         = ::GetWeapons;
    level.overrideMethods[level.commonFunctions.setInvulnerable]    = ::SetInvulnerable;
    level.overrideMethods[level.commonFunctions.showAlert]          = ::ShowAlert;

    scripts\_integration_base::AddClientCommand( "GivePerk",       true,  ::GivePerkImpl );
    scripts\_integration_base::AddClientCommand( "GiveKillstreak", true,  ::GiveKillstreakImpl );

    level notify( level.notifyTypes.gameFunctionsInitialized );
}

Log2Console( logLevel, message )
{
    Print( "[" + logLevel + "] " + message + "\n" );
}

GetTotalShotsFired()
{
    return maps\mp\gametypes\_persistence::statGet( "total_shots" );
}

IsBotWrapper( client )
{
    return client maps\mp\_utility::is_bot();
}

// Ties the player to something that can move
CarryPlayer()
{
    carrier = Spawn( "script_origin", self.origin );
    self LinkTo( carrier );
    return carrier;
}

GetXuidWrapper()
{
    return self GetGuid();
}

GetWeapons()
{
    return self GetWeaponsList();
}

// Setting the health would change its maximum as well
Hurt( damage )
{
    self DoDamage( damage, self.origin );
}

SetInvulnerable( isInvulnerable )
{
    if ( isInvulnerable )
    {
        self EnableInvulnerability();
    }
    else
    {
        self DisableInvulnerability();
    }
}

ShowAlert( title, message )
{
    self thread maps\mp\gametypes\_hud_message::oldNotifyMessage( title, message, undefined, ( 1, 0, 0 ), "mpl_sab_ui_suitcasebomb_timer", 7.5 );
}

GivePerkImpl( event, data )
{
    self SetPerk( data["perk"] );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["perk"] + "^7 to " + self.name );
}

GiveKillstreakImpl( event, data )
{
    if ( !IsDefined( level.killstreaks[data["killstreak"]] ) )
    {
        scripts\_integration_base::Reply( event, "There is no killstreak called ^5" + data["killstreak"] );
        return;
    }

    self thread maps\mp\gametypes\_hardpoints::giveKillstreak( data["killstreak"], undefined, true, true );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["killstreak"] + "^7 to " + self.name );
}
