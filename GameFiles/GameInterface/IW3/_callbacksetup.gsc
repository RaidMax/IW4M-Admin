/*********************************************************************************
 * The game has no folder of scripts that always start. This takes the place of  *
 * the first script that it runs, does the same, and starts the game interface.  *
 * With a mod that has this file already, only add the lines with "thread" there. *
 *********************************************************************************/

CodeCallback_StartGameType()
{
    if ( isDefined( level.gametypestarted ) && level.gametypestarted )
    {
        return;
    }

    thread scripts\_integration_base::Init();
    thread scripts\_integration_shared::Init();
    thread scripts\_integration_commands::Init();
    thread scripts\_integration_iw3::Init();

    [[level.callbackStartGameType]]();
    level.gametypestarted = true;
}

CodeCallback_PlayerConnect()
{
    self endon( "disconnect" );
    [[level.callbackPlayerConnect]]();
}

CodeCallback_PlayerDisconnect()
{
    self notify( "disconnect" );
    [[level.callbackPlayerDisconnect]]();
}

CodeCallback_PlayerDamage( eInflictor, eAttacker, iDamage, iDFlags, sMeansOfDeath, sWeapon, vPoint, vDir, sHitLoc, timeOffset )
{
    self endon( "disconnect" );
    [[level.callbackPlayerDamage]]( eInflictor, eAttacker, iDamage, iDFlags, sMeansOfDeath, sWeapon, vPoint, vDir, sHitLoc, timeOffset );
}

CodeCallback_PlayerKilled( eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, timeOffset, deathAnimDuration )
{
    self endon( "disconnect" );
    [[level.callbackPlayerKilled]]( eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, timeOffset, deathAnimDuration );
}

CodeCallback_PlayerLastStand( eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, timeOffset, deathAnimDuration )
{
    self endon( "disconnect" );
    [[level.callbackPlayerLastStand]]( eInflictor, eAttacker, iDamage, sMeansOfDeath, sWeapon, vDir, sHitLoc, timeOffset, deathAnimDuration );
}

SetupCallbacks()
{
    SetDefaultCallbacks();

    // for the damage callback
    level.iDFLAGS_RADIUS = 1;
    level.iDFLAGS_NO_ARMOR = 2;
    level.iDFLAGS_NO_KNOCKBACK = 4;
    level.iDFLAGS_PENETRATION = 8;
    level.iDFLAGS_NO_TEAM_PROTECTION = 16;
    level.iDFLAGS_NO_PROTECTION = 32;
    level.iDFLAGS_PASSTHRU = 64;
}

SetDefaultCallbacks()
{
    level.callbackStartGameType = maps\mp\gametypes\_globallogic::Callback_StartGameType;
    level.callbackPlayerConnect = maps\mp\gametypes\_globallogic::Callback_PlayerConnect;
    level.callbackPlayerDisconnect = maps\mp\gametypes\_globallogic::Callback_PlayerDisconnect;
    level.callbackPlayerDamage = maps\mp\gametypes\_globallogic::Callback_PlayerDamage;
    level.callbackPlayerKilled = maps\mp\gametypes\_globallogic::Callback_PlayerKilled;
    level.callbackPlayerLastStand = maps\mp\gametypes\_globallogic::Callback_PlayerLastStand;
}

// for a mode that is not supported
AbortLevel()
{
    level.callbackStartGameType = ::callbackVoid;
    level.callbackPlayerConnect = ::callbackVoid;
    level.callbackPlayerDisconnect = ::callbackVoid;
    level.callbackPlayerDamage = ::callbackVoid;
    level.callbackPlayerKilled = ::callbackVoid;
    level.callbackPlayerLastStand = ::callbackVoid;
    setDvar( "g_gametype", "dm" );
    exitLevel( false );
}

callbackVoid()
{
}
